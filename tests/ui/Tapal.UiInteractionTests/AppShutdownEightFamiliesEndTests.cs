// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Xunit;
using Xunit.Sdk;

namespace Tapal.UiInteractionTests;

// L3857 (TAPAL-R11-SHUTDOWN-EIGHT-FAMILIES-END-1): All 8 V6 public shutdown cause/admission/observation
// families against App.axaml.cs.
// L3314 (DOC-APP-DESKTOP-ATTACHMENT-COHERENCE-1): Both App.axaml.cs:92-100 InitialPreparation startup
// dispatch AND App.ProfileCaptureLifetime.cs:89 CloseComposerRecoveryAttachmentsAfterUiDrainAsync
// post-UI/pre-provider attachment close order.
public sealed class AppShutdownEightFamiliesEndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // L3314 (DOC-APP-DESKTOP-ATTACHMENT-COHERENCE-1) Part A: InitialPreparation non-null dispatches
    // OpenInitialPreparation (auto-opens MainWindow without LoadExistingChoices); null dispatches LoadExistingChoices.
    [AvaloniaFact]
    public async Task AppStartup_InitialPreparation_DispatchesPreparedOpeningInsteadOfLoadExistingChoices()
    {
        var rootPrepared = CreateCanonicalTempDirectory("tapal-app-initprep-");
        var platform1 = new LocalDevelopmentPlatformServices(rootPrepared, prefersReducedMotion: false, prefersDarkTheme: false);
        platform1.SetNetworkAvailableForTesting(false);
        await using var session1 = new ExplicitProfileStartupSession(platform1, platform1.Paths.DataDirectory,
            static creator => new DesktopRuleContinuityNativeBacking(creator));
        var prep = await session1.CreateDistinctAsync(CancellationToken.None);
        await session1.JoinAdmittedAsync();
        Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);

        var preparedSession = new InitialPreparationStartupSession(session1, prep);
        await using (var host = await AppHost.LaunchWithStartupFactoryAsync(rootPrepared, _ => preparedSession))
        {
            await WaitUntilAsync(
                () => ReadField(host.App, "mainViewModel") is MainWindowViewModel,
                "Expected App.OnFrameworkInitializationCompleted with non-null InitialPreparation to publish MainWindowViewModel.");
            var vm = Assert.IsType<MainWindowViewModel>(ReadField(host.App, "mainViewModel"));
            await vm.InitializeAsync();
            Assert.True(vm.IsStartupFoundationReady);
        }

        var rootNullPrep = CreateCanonicalTempDirectory("tapal-app-nullprep-");
        var platform2 = new LocalDevelopmentPlatformServices(rootNullPrep, prefersReducedMotion: false, prefersDarkTheme: false);
        platform2.SetNetworkAvailableForTesting(false);
        await using var session2 = new ExplicitProfileStartupSession(platform2, platform2.Paths.DataDirectory,
            static creator => new DesktopRuleContinuityNativeBacking(creator));
        var nullPrepSession = new InitialPreparationStartupSession(session2, initialPreparation: null);
        await using (var host2 = await AppHost.LaunchWithStartupFactoryAsync(rootNullPrep, _ => nullPrepSession))
        {
            await WaitUntilAsync(
                () => ReadField(host2.App, "profileStartupView") is not null,
                "Expected App to show ExplicitProfileStartupView when InitialPreparation is null.");
            Assert.Null(ReadField(host2.App, "mainViewModel"));
        }
    }

    // L3314 (DOC-APP-DESKTOP-ATTACHMENT-COHERENCE-1) Part B: ShutdownServicesAsync invokes
    // CloseComposerRecoveryAttachmentsAfterUiDrainAsync AFTER mainViewModel.DisposeAsync/helper/reply/sent drains
    // AND BEFORE StartCapturedProfileMutationClose & provider.DisposeAsync.
    [AvaloniaFact]
    public async Task AppShutdown_ClosesComposerRecoveryAttachments_AfterUiDrainAndBeforeProfileAndProviderDisposal()
    {
        var root = CreateCanonicalTempDirectory("tapal-app-attach-coherence-");
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        platform.SetNetworkAvailableForTesting(false);

        await using var host = await AppHost.CreatePreparedAsync(root, platform);
        var vm = host.ViewModel;
        await vm.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(vm), "Expected startup ready.");

        vm.ComposeNewCommand.Execute(null);
        vm.Composer.Subject = "Attachment Coherence Draft";
        vm.Composer.Body = "Body";
        var file = Path.Combine(host.ProfilePlatform.Paths.CacheDirectory, "coherence.txt");
        Directory.CreateDirectory(host.ProfilePlatform.Paths.CacheDirectory);
        await File.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes("attachment-coherence-bytes"));
        await vm.AddComposerAttachmentFilesAsync([file]);
        await WaitUntilAsync(
            () => vm.HasComposerRecovery && ReadField(vm, "composerRecoveryState") is ComposerRecoverySnapshot s && s.Attachments.Count == 1,
            "Expected persisted recovery snapshot with attachment.");

        var snapshot = Assert.IsType<ComposerRecoverySnapshot>(ReadField(vm, "composerRecoveryState"));
        var use = ComposerRecoveryAttachmentOutput.BorrowActualBytes(snapshot);
        Assert.NotNull(use);

        Task<bool> shutdownTask;
        using (ExecutionContext.SuppressFlow())
            shutdownTask = Task.Run(() => Tapal.App.App.RequestNativePlatformShutdownAsync(platform));
        try
        {
            await WaitUntilAsync(() =>
            {
                var capture = ReadField(host.App, "profileMutationLifetimeCapture");
                return capture is not null && ReadField(capture, "ActualAttachmentClose") is Task;
            }, "Expected CloseComposerRecoveryAttachmentsAfterUiDrainAsync to start after MainWindowViewModel.DisposeAsync.");

            var captureObj = ReadField(host.App, "profileMutationLifetimeCapture")!;
            var attachmentCloseTask = Assert.IsAssignableFrom<Task>(ReadField(captureObj, "ActualAttachmentClose"));
            Assert.True((bool)ReadField(vm, "disposed")!);
            Assert.False(attachmentCloseTask.IsCompleted);
            Assert.False((bool)ReadField(captureObj, "CloseStarted")!);
            Assert.Null(ReadField(captureObj, "ActualClose"));
            Assert.Null(ReadField(captureObj, "ActualDocumentClose"));
            Assert.False(shutdownTask.IsCompleted);
        }
        finally
        {
            use!.Dispose();
        }

        Assert.True(await shutdownTask);
        var completedCapture = ReadField(host.App, "profileMutationLifetimeCapture")!;
        Assert.True((bool)ReadField(completedCapture, "CloseStarted")!);
        Assert.True(Assert.IsAssignableFrom<Task>(ReadField(completedCapture, "ActualAttachmentClose")).IsCompletedSuccessfully);
        Assert.True(Assert.IsAssignableFrom<Task>(ReadField(completedCapture, "ActualClose")).IsCompletedSuccessfully);
        Assert.True(Assert.IsAssignableFrom<Task>(ReadField(completedCapture, "ActualDocumentClose")).IsCompletedSuccessfully);
        Assert.Null(ReadField(host.App, "services"));
    }

    // V6 Family 1: Unknown/no flight with refused credentials OR held Prepare/Consume form OR Release fault.
    [AvaloniaFact]
    public async Task V6_Family1_UnknownRequest_WithRefusedCredentialsOrHeldFormPrepareOrReleaseThrow_RefusesWithoutAdmittingShutdown()
    {
        var root = CreateCanonicalTempDirectory("tapal-v6-family1-");
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        platform.SetNetworkAvailableForTesting(false);

        await using var host = await AppHost.CreatePreparedAsync(root, platform);
        var vm = host.ViewModel;
        await vm.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(vm), "Expected startup ready.");

        // 1a. Refused initial credentials (Onboarding.Secret non-empty) vetoes unknown Quit before forms.
        var initialArgs = new ShutdownRequestedEventArgs();
        vm.Onboarding.Secret = "unfinished-secret";
        host.DesktopProxy.RaiseShutdownRequested(initialArgs);
        await WaitForPreflightClearedAsync(host.App);
        Assert.Null(ReadField(host.App, "shutdownTask"));
        Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);
        // Same already-held refused request args cannot be renewed even after secret is cleared.
        vm.Onboarding.Secret = string.Empty;
        host.DesktopProxy.RaiseShutdownRequested(initialArgs);
        Assert.Null(ReadField(host.App, "shutdownTask"));

        // 1b. Refused form Prepare holds (Privacy unconfirmed + AccountSetup + Composer conflict).
        typeof(MainWindowViewModel).GetField("privacyChoiceCaptureFailure", AllInstanceFlags)!
            .SetValue(vm, new InvalidOperationException("privacy-held-prepare"));
        host.DesktopProxy.RaiseShutdownRequested();
        await WaitForPreflightClearedAsync(host.App);
        Assert.Null(ReadField(host.App, "shutdownTask"));
        Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);
        typeof(MainWindowViewModel).GetField("privacyChoiceCaptureFailure", AllInstanceFlags)!.SetValue(vm, null);

        // AccountSetup dirty/unavailable Prepare false + ReportAccountSetupOrdinaryDesktopCloseHeld.
        // Keep this missing-key hold on its own AppHost because KeepAccountSetupCheckpoint retains the expected DocumentOperationFailureException on VM disposal.
        var root1b = CreateCanonicalTempDirectory("tapal-v6-f1-acct-");
        var platform1b = new LocalDevelopmentPlatformServices(root1b, prefersReducedMotion: false, prefersDarkTheme: false);
        platform1b.SetNetworkAvailableForTesting(false);
        await using (var host1b = await AppHost.CreatePreparedAsync(root1b, platform1b))
        {
            var vm1b = host1b.ViewModel;
            await vm1b.InitializeAsync();
            await WaitUntilAsync(() => IsPrivacyConfirmed(vm1b), "Expected startup ready for 1b.");

            vm1b.Onboarding.EmailAddress = "held-account-prepare@example.com";
            host1b.DesktopProxy.RaiseShutdownRequested();
            await WaitForPreflightClearedAsync(host1b.App);
            Assert.NotNull(ReadField(host1b.App, "journalDesktopClosePreflightFailure"));
            Assert.Null(ReadField(host1b.App, "shutdownTask"));
            Assert.Equal(0, host1b.DesktopProxy.ShutdownCallCount);

            var acctFault = await Assert.ThrowsAsync<DocumentOperationFailureException>(() => vm1b.DisposeAsync().AsTask());
            host1b.AllowExpectedCloseFault(acctFault);
            Assert.False(await vm1b.PrepareAccountSetupOrdinaryDesktopCloseAsync());
        }

        // 1c. Form Prepare false on ComposerInput conflict.
        vm.ComposeNewCommand.Execute(null);
        vm.Composer.Subject = "Held Unsaved Composer";
        await WaitUntilAsync(
            () => vm.HasComposerRecovery && ReadField(vm, "composerRecoveryState") is ComposerRecoverySnapshot hs && hs.Subject == "Held Unsaved Composer",
            "Expected 1c Composer draft saved.");
        typeof(MainWindowViewModel).GetField("composerRecoveryConflict", AllInstanceFlags)!.SetValue(vm, true);
        vm.Composer.Subject = "Held Unsaved Composer Uncovered";
        host.DesktopProxy.RaiseShutdownRequested();
        await WaitForPreflightClearedAsync(host.App);
        Assert.Null(ReadField(host.App, "shutdownTask"));
        Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);

        // 1d. Consume false during TryConsumeOrdinaryDesktopClose (Privacy & final Onboarding.Secret credential check).
        typeof(MainWindowViewModel).GetField("composerRecoveryConflict", AllInstanceFlags)!.SetValue(vm, false);
        Assert.True(await vm.PreparePrivacyChoicesOrdinaryDesktopCloseAsync());
        typeof(MainWindowViewModel).GetField("privacyChoiceCaptureFailure", AllInstanceFlags)!
            .SetValue(vm, new InvalidOperationException("privacy-changed-before-consume"));
        var sourceObj = CreateOrdinarySource(host.App);
        var consumeOk = (bool)typeof(Tapal.App.App)
            .GetMethod("TryConsumeOrdinaryDesktopClose", AllInstanceFlags)!
            .Invoke(host.App, [sourceObj, host.Lifetime])!;
        Assert.False(consumeOk);
        vm.ReleasePrivacyChoicesOrdinaryDesktopClose();
        typeof(MainWindowViewModel).GetField("privacyChoiceCaptureFailure", AllInstanceFlags)!.SetValue(vm, null);

        vm.Onboarding.Secret = "late-final-secret";
        var finalCredOk = (bool)typeof(Tapal.App.App)
            .GetMethod("TryConsumeOrdinaryDesktopClose", AllInstanceFlags)!
            .Invoke(host.App, [sourceObj, host.Lifetime])!;
        Assert.False(finalCredOk);
        vm.Onboarding.Secret = string.Empty;
        Assert.Null(ReadField(host.App, "shutdownTask"));
        Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);

        // 1e. Release fault after original refusal records journalDesktopClosePreflightFailure without admitting shutdown.
        var root1e = CreateCanonicalTempDirectory("tapal-v6-f1-relthrow-");
        var platform1e = new LocalDevelopmentPlatformServices(root1e, prefersReducedMotion: false, prefersDarkTheme: false);
        platform1e.SetNetworkAvailableForTesting(false);
        await using var host1e = await AppHost.CreatePreparedAsync(root1e, platform1e);
        var vm1e = host1e.ViewModel;
        await vm1e.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(vm1e), "Expected startup ready for 1e.");

        vm1e.ComposeNewCommand.Execute(null);
        vm1e.Composer.Subject = "Release Fault Draft";
        await WaitUntilAsync(
            () => vm1e.HasComposerRecovery && ReadField(vm1e, "composerRecoveryState") is ComposerRecoverySnapshot rs && rs.Subject == "Release Fault Draft",
            "Expected Release Fault Draft saved.");
        typeof(MainWindowViewModel).GetField("composerRecoveryConflict", AllInstanceFlags)!.SetValue(vm1e, true);
        vm1e.Composer.Subject = "Release Fault Draft Uncovered";
        var releaseSentinel = new InvalidOperationException("simulated-notify-release-debt");
        void ThrowOnVerifyCloseNotify(object? _, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(vm1e.IsComposerPreservedInputRunning) && vm1e.IsComposerPreservedInputRunning)
            {
                typeof(MainWindowViewModel).GetField("composerPreservedRetirementFailure", AllInstanceFlags)!
                    .SetValue(vm1e, releaseSentinel);
                throw releaseSentinel;
            }
        }
        vm1e.PropertyChanged += ThrowOnVerifyCloseNotify;
        try
        {
            host1e.DesktopProxy.RaiseShutdownRequested();
            await WaitForPreflightClearedAsync(host1e.App);
        }
        finally
        {
            vm1e.PropertyChanged -= ThrowOnVerifyCloseNotify;
        }
        Assert.NotNull(ReadField(host1e.App, "journalDesktopClosePreflightFailure"));
        Assert.Null(ReadField(host1e.App, "shutdownTask"));
        Assert.Equal(0, host1e.DesktopProxy.ShutdownCallCount);
        host1e.AllowExpectedCloseFault(releaseSentinel);
        var closeDebt = await Assert.ThrowsAsync<InvalidOperationException>(() => vm1e.DisposeAsync().AsTask());
        Assert.Same(releaseSentinel, closeDebt);
    }

    // V6 Family 2: Unknown/no flight with all actual ordinary checks successful (normalTrueExit0 & normalFalseExit1).
    [AvaloniaFact]
    public async Task V6_Family2_UnknownRequest_AllChecksPass_AdmitsOneFlightAndExitsWithZeroOrOne()
    {
        // 2a. Normal true -> Exit(0)
        var root0 = CreateCanonicalTempDirectory("tapal-v6-f2-zero-");
        var platform0 = new LocalDevelopmentPlatformServices(root0, prefersReducedMotion: false, prefersDarkTheme: false);
        platform0.SetNetworkAvailableForTesting(false);
        await using (var host = await AppHost.CreatePreparedAsync(root0, platform0))
        {
            await host.ViewModel.InitializeAsync();
            await WaitUntilAsync(() => IsPrivacyConfirmed(host.ViewModel), "Expected startup ready.");

            host.DesktopProxy.RaiseShutdownRequested();
            host.DesktopProxy.RaiseShutdownRequested(); // Duplicate same-app request coalesces to one flight
            await WaitUntilAsync(() => ReadField(host.App, "shutdownTask") is Task<bool> t && t.IsCompleted, "Expected shutdownTask completion.");

            var firstFlight = Assert.IsAssignableFrom<Task<bool>>(ReadField(host.App, "shutdownTask"));
            Assert.True(await firstFlight);
            Assert.Equal(1, host.DesktopProxy.ShutdownCallCount);
            Assert.Equal([0], host.DesktopProxy.ExitCodes);
        }

        // 2b. Normal false (failing provider disposal during shutdown) -> Exit(1)
        var root1 = CreateCanonicalTempDirectory("tapal-v6-f2-one-");
        var platform1 = new LocalDevelopmentPlatformServices(root1, prefersReducedMotion: false, prefersDarkTheme: false);
        platform1.SetNetworkAvailableForTesting(false);
        await using (var host = await AppHost.CreatePreparedAsync(root1, platform1))
        {
            await host.ViewModel.InitializeAsync();
            await WaitUntilAsync(() => IsPrivacyConfirmed(host.ViewModel), "Expected startup ready.");

            // Seed a startup UI failure on rootStartupUiFirstFailure so ordinary preflight passes,
            // RunSharedShutdownBodyAsync sees firstError, ShutdownServicesAsync returns false -> Shutdown(1).
            typeof(Tapal.App.App).GetField("rootStartupUiFirstFailure", AllInstanceFlags)!
                .SetValue(host.App, new InvalidOperationException("family2-exit1-fault"));

            host.DesktopProxy.RaiseShutdownRequested();
            await WaitUntilAsync(() => ReadField(host.App, "shutdownTask") is Task<bool> t && t.IsCompleted, "Expected shutdownTask completion.");
            var failedFlight = Assert.IsAssignableFrom<Task<bool>>(ReadField(host.App, "shutdownTask"));
            Assert.False(await failedFlight);
            Assert.Equal(1, host.DesktopProxy.ShutdownCallCount);
            Assert.Equal([1], host.DesktopProxy.ExitCodes);
        }
    }

    // V6 Family 3: Native(false) already running before/after snapshot or after normal return,
    // followed by canceled Unknown lifetime OR ordinary Window request without prior lifetime event.
    [AvaloniaFact]
    public async Task V6_Family3_RunningOrCompletedNativeShutdown_AttachesLaterDesktopOrWindowRequestAndExits()
    {
        foreach (var afterNormalReturn in new[] { false, true })
        foreach (var useWindowClose in new[] { false, true })
        {
            var root = CreateCanonicalTempDirectory("tapal-v6-f3-");
            var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            platform.SetNetworkAvailableForTesting(false);
            await using var host = await AppHost.CreatePreparedAsync(root, platform);
            await host.ViewModel.InitializeAsync();

            var nativeTask = Tapal.App.App.RequestNativePlatformShutdownAsync(platform);
            if (afterNormalReturn)
                Assert.True(await nativeTask);

            if (useWindowClose)
                host.MainWindow.Close();
            else
                host.DesktopProxy.RaiseShutdownRequested();

            await WaitUntilAsync(
                () => host.DesktopProxy.ShutdownCallCount == 1,
                "Expected attached desktop observer to resume desktop shutdown after native flight.");
            Assert.True(await nativeTask);
            Assert.Equal([0], host.DesktopProxy.ExitCodes);
        }
    }

    // V6 Family 4: Independent native admission while ordinary preflight awaits (native wins, owner changes).
    [AvaloniaFact]
    public async Task V6_Family4_NativeWinsWhileOrdinaryPreflightAwaits_PreservesNativeOriginAndForeignOwnerRefusal()
    {
        var root = CreateCanonicalTempDirectory("tapal-v6-f4-");
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        platform.SetNetworkAvailableForTesting(false);
        await using var host = await AppHost.CreatePreparedAsync(root, platform);
        await host.ViewModel.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(host.ViewModel), "Expected startup ready.");

        // 4a. Native owner mismatch refuses RequestNativePlatformShutdownAsync without admitting shutdown.
        var foreignPlatform = new LocalDevelopmentPlatformServices(
            CreateCanonicalTempDirectory("tapal-v6-foreign-"), prefersReducedMotion: false, prefersDarkTheme: false);
        Assert.False(await Tapal.App.App.RequestNativePlatformShutdownAsync(foreignPlatform));
        Assert.Null(ReadField(host.App, "shutdownTask"));

        // 4b. Seed a saved composer draft matching raw editor under conflict so PrepareComposerInputOrdinaryDesktopCloseAsync
        // genuinely yields on async ProfileDocumentCapture before GetOrStartSharedShutdown, letting native win the race.
        var vm4 = host.ViewModel;
        vm4.ComposeNewCommand.Execute(null);
        vm4.Composer.Subject = "Race Draft";
        vm4.Composer.Body = "Race Body";
        await WaitUntilAsync(
            () => vm4.HasComposerRecovery &&
                  ReadField(vm4, "composerRecoveryState") is ComposerRecoverySnapshot s &&
                  s.Subject == "Race Draft" &&
                  s.Body == "Race Body" &&
                  ((SemaphoreSlim)ReadField(vm4, "composerRecoveryGate")!).CurrentCount == 1,
            "Expected Race Draft persisted before native race.");
        typeof(MainWindowViewModel).GetField("composerRecoveryConflict", AllInstanceFlags)!.SetValue(vm4, true);

        var writerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoverySvc = host.Services.GetRequiredService<ComposerRecoveryService>();
        var holdWriter = ProfileDocumentMutationOwnership.RunAsync(recoverySvc, () => writerGate.Task, CancellationToken.None);
        try
        {
            host.DesktopProxy.RaiseShutdownRequested();
            await WaitUntilAsync(
                () => ReadField(vm4, "composerOrdinaryCloseChoice") is { } ch && ReadField(ch, "ActualCloseCoverage") is Task,
                "Expected VerifyOrdinaryClose to enter ActualCloseCoverage before native wins.");
            Assert.Null(ReadField(host.App, "shutdownTask"));
            var nativeWin = Tapal.App.App.RequestNativePlatformShutdownAsync(platform);
            writerGate.TrySetResult();
            await holdWriter;
            await WaitUntilAsync(() => nativeWin.IsCompleted && host.DesktopProxy.ShutdownCallCount == 1,
                "Expected native flight winning during awaited ordinary preflight to drive exit via attached observer.");
            await WaitForPreflightClearedAsync(host.App);
            Assert.True(await nativeWin);
            var admission = ReadField(host.App, "sharedShutdownAdmission")!;
            Assert.Equal("OriginalNativeRequest", ReadProperty(admission, "Origin")!.ToString());
        }
        finally
        {
            writerGate.TrySetResult();
            try { await holdWriter; } catch { }
        }
    }

    // V6 Family 5: Duplicate, reentrant, foreign-owner, stale-lifetime/window, self-join, unknown-no-window sampling.
    [AvaloniaFact]
    public async Task V6_Family5_ReentrantForeignStaleAndSelfJoinRequests_AreRefusedAndNeverCoalesceAcrossOwners()
    {
        var root = CreateCanonicalTempDirectory("tapal-v6-f5-");
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        platform.SetNetworkAvailableForTesting(false);
        await using var host = await AppHost.CreatePreparedAsync(root, platform);
        await host.ViewModel.InitializeAsync();

        // Unknown lifetime never samples Window or infers WindowCloseReason.
        host.DesktopProxy.RaiseShutdownRequested();
        var req = ReadField(host.App, "desktopShutdownRequest") ?? ReadField(host.App, "heldDesktopShutdownRequest");
        Assert.NotNull(req);
        Assert.Equal("UnknownLifetimeRequest", ReadProperty(req!, "Origin")!.ToString());
        Assert.Null(ReadProperty(req!, "ObservedWindowCloseReason"));
        Assert.Null(ReadProperty(req!, "OriginalWindow"));
        await WaitUntilAsync(() => host.DesktopProxy.ShutdownCallCount == 1, "Expected shutdown completion.");

        // Reentrant native self-join inside shared shutdown body callback throws InvalidOperationException.
        var root2 = CreateCanonicalTempDirectory("tapal-v6-f5-reentry-");
        var platform2 = new LocalDevelopmentPlatformServices(root2, prefersReducedMotion: false, prefersDarkTheme: false);
        platform2.SetNetworkAvailableForTesting(false);
        await using var session2 = new ExplicitProfileStartupSession(platform2, platform2.Paths.DataDirectory,
            static creator => new DesktopRuleContinuityNativeBacking(creator));
        InvalidOperationException? selfJoinError = null;
        var reentrantStartup = new CallbackStartupSession(session2, () =>
        {
            try { _ = Tapal.App.App.RequestNativePlatformShutdownAsync(platform2).GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) { selfJoinError = ex; }
        });
        await using (var host2 = await AppHost.LaunchWithStartupFactoryAsync(root2, _ => reentrantStartup))
        {
            Assert.True(await Tapal.App.App.RequestNativePlatformShutdownAsync(platform2));
            Assert.NotNull(selfJoinError);
        }

        // Stale window cannot drive exit against a replacement Window.
        var root3 = CreateCanonicalTempDirectory("tapal-v6-f5-stalewin-");
        var platform3 = new LocalDevelopmentPlatformServices(root3, prefersReducedMotion: false, prefersDarkTheme: false);
        platform3.SetNetworkAvailableForTesting(false);
        await using var host3 = await AppHost.CreatePreparedAsync(root3, platform3);
        await host3.ViewModel.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(host3.ViewModel), "Expected startup ready.");

        host3.MainWindow.Close();
        // Replace lifetime MainWindow before resumption runs: original Window request becomes stale & held.
        host3.Lifetime.MainWindow = new Window();
        await WaitUntilAsync(() => ReadField(host3.App, "heldDesktopShutdownRequest") is not null,
            "Expected replaced MainWindow to hold stale Window shutdown request without calling Exit.");
        Assert.Equal(0, host3.DesktopProxy.ShutdownCallCount);

        // Foreign lifetime does not coalesce.
        var foreignLifetime = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy>();
        Assert.False((bool)typeof(Tapal.App.App)
            .GetMethod("TryConsumeOrdinaryDesktopClose", AllInstanceFlags)!
            .Invoke(host3.App, [CreateOrdinarySource(host3.App), foreignLifetime])!);
    }

    // V6 Family 6: Actual Window public OSShutdown vs normal/Undefined close.
    [AvaloniaFact]
    public async Task V6_Family6_WindowCloseReasons_DistinguishOSShutdownDirectBegin_FromNormalAndUndefinedPreflight()
    {
        var closeCore = typeof(Window).GetMethod("CloseCore", AllInstanceFlags, [typeof(WindowCloseReason), typeof(bool), typeof(bool)]);
        Assert.NotNull(closeCore);

        // 6a. WindowCloseReason.OSShutdown triggers direct BeginShutdown (resumeDesktop: false, ObservedWindowClosing).
        var rootOs = CreateCanonicalTempDirectory("tapal-v6-f6-os-");
        var platformOs = new LocalDevelopmentPlatformServices(rootOs, prefersReducedMotion: false, prefersDarkTheme: false);
        platformOs.SetNetworkAvailableForTesting(false);
        await using (var host = await AppHost.CreatePreparedAsync(rootOs, platformOs))
        {
            await host.ViewModel.InitializeAsync();
            closeCore!.Invoke(host.MainWindow, [WindowCloseReason.OSShutdown, false, false]);
            await WaitUntilAsync(() => ReadField(host.App, "shutdownTask") is Task<bool> t && t.IsCompleted,
                "Expected OSShutdown WindowClosing to complete shared shutdown directly.");
            var admission = ReadField(host.App, "sharedShutdownAdmission")!;
            Assert.Equal("ObservedWindowClosing", ReadProperty(admission, "Origin")!.ToString());
            Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);
        }

        // 6b & 6c. WindowCloseReason.WindowClosing and WindowCloseReason.Undefined route through ordinary preflight + ObservedWindowClosing.
        foreach (var reason in new[] { WindowCloseReason.WindowClosing, WindowCloseReason.Undefined })
        {
            var rootOrd = CreateCanonicalTempDirectory("tapal-v6-f6-ord-");
            var platformOrd = new LocalDevelopmentPlatformServices(rootOrd, prefersReducedMotion: false, prefersDarkTheme: false);
            platformOrd.SetNetworkAvailableForTesting(false);
            await using var host = await AppHost.CreatePreparedAsync(rootOrd, platformOrd);
            await host.ViewModel.InitializeAsync();
            await WaitUntilAsync(() => IsPrivacyConfirmed(host.ViewModel), "Expected startup ready.");

            closeCore!.Invoke(host.MainWindow, [reason, false, false]);
            await WaitUntilAsync(() => host.DesktopProxy.ShutdownCallCount == 1,
                $"Expected {reason} close to go through preflight and exit.");
            var req = ReadField(host.App, "desktopShutdownResumptionRequest")!;
            Assert.Equal("ObservedWindowClosing", ReadProperty(req, "Origin")!.ToString());
            Assert.Equal(reason, ReadProperty(req, "ObservedWindowCloseReason"));
        }
    }

    // V6 Family 7: No MainWindow + off-UI refusal + actual lifetime Exit acknowledgement.
    [AvaloniaFact]
    public async Task V6_Family7_NoMainWindow_OffUiUnknownHeld_AndActualExitAcknowledges()
    {
        var root = CreateCanonicalTempDirectory("tapal-v6-f7-");
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        platform.SetNetworkAvailableForTesting(false);
        await using var host = await AppHost.CreatePreparedAsync(root, platform);
        await host.ViewModel.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(host.ViewModel), "Expected startup ready.");

        // 7a. Remove MainWindow (null) -> off-UI Unknown ShutdownRequested is held without invoking editor/UI close calls.
        host.Lifetime.MainWindow = null;
        var offUiDone = new ManualResetEventSlim(false);
        new Thread(() =>
        {
            host.DesktopProxy.RaiseShutdownRequested();
            offUiDone.Set();
        }).Start();
        Assert.True(offUiDone.Wait(TimeSpan.FromSeconds(5)));
        Assert.NotNull(ReadField(host.App, "heldDesktopShutdownRequest"));
        Assert.Null(ReadField(host.App, "shutdownTask"));

        // 7b. Actual UI-thread Unknown with MainWindow=null still preflights cleanly and resumes Exit.
        host.DesktopProxy.RaiseShutdownRequested();
        await WaitUntilAsync(() => host.DesktopProxy.ShutdownCallCount == 1 && (bool)ReadField(host.App, "exitObserved")!,
            "Expected UI Unknown with no MainWindow to complete preflight and observe Exit.");
    }

    // V6 Family 8: Faulted shared shutdown observer retention, stale source validation hold (sourceKnownFalse),
    // and later actual Exit after held unknown request. Note: actualVerifiedSourceShutdownThrows,
    // actualVerifiedSourceShutdownReturnsButExitMissing, and unconfirmed post/callback timeout reach
    // App.axaml.cs:1406 Environment.Exit(1) or 30s UI starvation and are unsafe to invoke unguarded in-process.
    [AvaloniaFact]
    public async Task V6_Family8_HeldRequestObserverAndResumptionFailures_RetainFailureWithoutFalseExit()
    {
        // 8a. Faulted shared shutdown Task observed by ObserveDesktopShutdownRequestAsync holds request
        //     with Failure retained and without invoking Exit.
        var root = CreateCanonicalTempDirectory("tapal-v6-f8-");
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        platform.SetNetworkAvailableForTesting(false);
        var sentinel = new InvalidOperationException("v6-family8-shared-fault");
        await using (var host = await AppHost.CreatePreparedAsync(root, platform))
        {
            await host.ViewModel.InitializeAsync();
            await WaitUntilAsync(() => IsPrivacyConfirmed(host.ViewModel), "Expected startup ready.");

            var faulted = Task.FromException<bool>(sentinel);
            _ = faulted.Exception;
            var originType = typeof(Tapal.App.App).GetNestedType("ShutdownAdmissionOrigin", AllInstanceFlags)!;
            var nativeOrigin = Enum.Parse(originType, "OriginalNativeRequest");
            var admissionType = typeof(Tapal.App.App).GetNestedType("SharedShutdownAdmission", AllInstanceFlags)!;
            var admission = Activator.CreateInstance(
                admissionType, AllInstanceFlags, null, [faulted, nativeOrigin, platform, null], null)!;
            typeof(Tapal.App.App).GetField("shutdownTask", AllInstanceFlags)!.SetValue(host.App, faulted);
            typeof(Tapal.App.App).GetField("sharedShutdownAdmission", AllInstanceFlags)!.SetValue(host.App, admission);

            host.DesktopProxy.RaiseShutdownRequested();
            await WaitUntilAsync(() => ReadField(host.App, "heldDesktopShutdownRequest") is not null,
                "Expected desktop observer to hold faulted shared shutdown without invoking Exit.");
            var heldReq = ReadField(host.App, "heldDesktopShutdownRequest")!;
            Assert.Same(sentinel, ReadField(heldReq, "Failure"));
            Assert.Same(sentinel, ReadField(host.App, "desktopShutdownRequestFailure"));
            Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);

            // 8b. Later actual Exit after held unknown acknowledges Exit without rewriting held request Failure.
            host.DesktopProxy.RaiseExit(1);
            Assert.True((bool)ReadField(host.App, "exitObserved")!);
            Assert.Same(sentinel, ReadField(heldReq, "Failure"));
        }

        // 8c. Source known false before posted resume callback holds cleanly without hitting Environment.Exit(1).
        var rootStale = CreateCanonicalTempDirectory("tapal-v6-f8-stale-");
        var platformStale = new LocalDevelopmentPlatformServices(rootStale, prefersReducedMotion: false, prefersDarkTheme: false);
        platformStale.SetNetworkAvailableForTesting(false);
        await using var host2 = await AppHost.CreatePreparedAsync(rootStale, platformStale);
        await host2.ViewModel.InitializeAsync();
        await WaitUntilAsync(() => IsPrivacyConfirmed(host2.ViewModel), "Expected startup ready.");

        host2.MainWindow.Close();
        host2.Lifetime.MainWindow = new Window();
        await WaitUntilAsync(() => ReadField(host2.App, "heldDesktopShutdownRequest") is not null,
            "Expected stale source validation hold without invoking Environment.Exit(1).");
        var held = ReadField(host2.App, "heldDesktopShutdownRequest")!;
        Assert.False((bool)ReadField(held, "Pending")!);
        Assert.Equal(0, host2.DesktopProxy.ShutdownCallCount);
    }

    // V6 Family 8 remaining exit-resumption cases:
    // (d) verified current source where Shutdown() throws invokes ForcedProcessExitHandler(1) without leaving app alive;
    // (e) verified current source where Shutdown() returns without raising Exit hits timeout -> ForcedProcessExitHandler(1).
    [AvaloniaFact]
    public async Task V6_Family8_VerifiedSourceShutdownThrow_AndMissingExit_InvokeForcedExitFallbackWithoutFalseSuccess()
    {
        var previousTimeout = Tapal.App.App.DesktopExitTimeoutValue;
        var previousExitHandler = Tapal.App.App.ForcedProcessExitHandler;
        try
        {
            var recordedExitCodes = new List<int>();
            Tapal.App.App.DesktopExitTimeoutValue = TimeSpan.FromSeconds(5);
            Tapal.App.App.ForcedProcessExitHandler = code => recordedExitCodes.Add(code);

            // 8d. Shutdown() throws after OwnsDesktopShutdownRequestSource + resumeSourceAdmission == 1 -> ForcedProcessExitHandler(1).
            var rootThrow = CreateCanonicalTempDirectory("tapal-v6-f8-throw-");
            var platformThrow = new LocalDevelopmentPlatformServices(rootThrow, prefersReducedMotion: false, prefersDarkTheme: false);
            platformThrow.SetNetworkAvailableForTesting(false);
            try
            {
                await using var hostThrow = await AppHost.CreatePreparedAsync(rootThrow, platformThrow);
                await hostThrow.ViewModel.InitializeAsync();
                await WaitUntilAsync(() => IsPrivacyConfirmed(hostThrow.ViewModel), "Expected startup ready.");

                hostThrow.DesktopProxy.ShutdownExceptionToThrow = new InvalidOperationException("v6-family8-shutdown-throw");
                hostThrow.DesktopProxy.RaiseShutdownRequested();

                await WaitUntilAsync(() => recordedExitCodes.Count == 1, "Expected ForcedProcessExitHandler(1) after Shutdown threw.");
                Assert.Equal([1], recordedExitCodes);
                Assert.False((bool)ReadField(hostThrow.App, "exitObserved")!);
                Assert.IsType<InvalidOperationException>(ReadField(hostThrow.App, "desktopShutdownRequestFailure"));
            }
            finally
            {
                try { Directory.Delete(rootThrow, recursive: true); } catch { }
            }

            // 8e. Shutdown() returns normally without raising Exit -> timeout expires -> ForcedProcessExitHandler(1).
            Tapal.App.App.DesktopExitTimeoutValue = TimeSpan.FromMilliseconds(40);
            var rootMissingExit = CreateCanonicalTempDirectory("tapal-v6-f8-noexit-");
            var platformMissing = new LocalDevelopmentPlatformServices(rootMissingExit, prefersReducedMotion: false, prefersDarkTheme: false);
            platformMissing.SetNetworkAvailableForTesting(false);
            try
            {
                await using var hostMissing = await AppHost.CreatePreparedAsync(rootMissingExit, platformMissing);
                await hostMissing.ViewModel.InitializeAsync();
                await WaitUntilAsync(() => IsPrivacyConfirmed(hostMissing.ViewModel), "Expected startup ready.");

                hostMissing.DesktopProxy.RaiseExitOnShutdown = false;
                hostMissing.DesktopProxy.RaiseShutdownRequested();

                await WaitUntilAsync(() => recordedExitCodes.Count == 2, "Expected ForcedProcessExitHandler(1) when Exit did not fire.");
                Assert.Equal([1, 1], recordedExitCodes);
                Assert.False((bool)ReadField(hostMissing.App, "exitObserved")!);
                Assert.IsType<TimeoutException>(ReadField(hostMissing.App, "desktopShutdownRequestFailure"));
            }
            finally
            {
                try { Directory.Delete(rootMissingExit, recursive: true); } catch { }
            }
        }
        finally
        {
            Tapal.App.App.DesktopExitTimeoutValue = previousTimeout;
            Tapal.App.App.ForcedProcessExitHandler = previousExitHandler;
        }
    }

    public class ThrowingShutdownLifetimeProxy : DispatchProxy
    {
        private EventHandler<ShutdownRequestedEventArgs>? shutdownRequested;
        private EventHandler<ControlledApplicationLifetimeExitEventArgs>? exit;
        private EventHandler<ControlledApplicationLifetimeStartupEventArgs>? startup;
        private Window? mainWindow;

        public Exception FailureToThrow { get; set; } = new InvalidOperationException("shutdown failed");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_MainWindow": return mainWindow;
                case "set_MainWindow": mainWindow = args![0] as Window; return null;
                case "get_Args": return Array.Empty<string>();
                case "get_Windows": return mainWindow is null ? Array.Empty<Window>() : new[] { mainWindow };
                case "add_ShutdownRequested": shutdownRequested += (EventHandler<ShutdownRequestedEventArgs>)args![0]!; return null;
                case "remove_ShutdownRequested": shutdownRequested -= (EventHandler<ShutdownRequestedEventArgs>)args![0]!; return null;
                case "add_Exit": exit += (EventHandler<ControlledApplicationLifetimeExitEventArgs>)args![0]!; return null;
                case "remove_Exit": exit -= (EventHandler<ControlledApplicationLifetimeExitEventArgs>)args![0]!; return null;
                case "add_Startup": startup += (EventHandler<ControlledApplicationLifetimeStartupEventArgs>)args![0]!; return null;
                case "remove_Startup": startup -= (EventHandler<ControlledApplicationLifetimeStartupEventArgs>)args![0]!; return null;
                case "Shutdown": throw FailureToThrow;
                default: return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
            }
        }
    }

    private static bool IsPrivacyConfirmed(MainWindowViewModel vm) =>
        typeof(MainWindowViewModel).GetProperty("PrivacyChoicesConfirmed", AllInstanceFlags)?.GetValue(vm) is true;

    private static object CreateOrdinarySource(Tapal.App.App app)
    {
        var type = typeof(Tapal.App.App).GetNestedType("OrdinaryDesktopCloseSource", AllInstanceFlags)!;
        return Activator.CreateInstance(type, AllInstanceFlags, null,
            [ReadField(app, "mainViewModel"), ReadField(app, "mainView"), ReadField(app, "rootStartupUiReservation")],
            null)!;
    }

    private static async Task WaitForPreflightClearedAsync(Tapal.App.App app)
    {
        await WaitUntilAsync(
            () => ReadField(app, "journalDesktopClosePreflight") is Task t && t.IsCompleted &&
                  ReadField(app, "journalDesktopClosePreflightOwner") is null,
            "Expected ordinary desktop close preflight to finish and clear its owner.");
    }

    private static object? ReadField(object target, string name) =>
        target.GetType().GetField(name, AllInstanceFlags)?.GetValue(target) ??
        target.GetType().GetProperty(name, AllInstanceFlags)?.GetValue(target);

    private static object? ReadProperty(object target, string name) =>
        target.GetType().GetProperty(name, AllInstanceFlags)?.GetValue(target);

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            if (DateTime.UtcNow > deadline) throw new XunitException(failureMessage);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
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

    private sealed class CallbackStartupSession(
        ExplicitProfileStartupSession inner,
        Action onPreventNewAdmissions) : IExplicitProfileStartupSession
    {
        public bool IsOpen => inner.IsOpen;
        public bool CanCreateNew => inner.CanCreateNew;
        public string CreationAvailabilityDetail => inner.CreationAvailabilityDetail;
        public ExplicitProfileStartupPreparation? InitialPreparation => inner.InitialPreparation;
        public IPlatformServices PhysicalPlatformOwner => inner.PhysicalPlatformOwner;
        public void PreventNewAdmissions()
        {
            onPreventNewAdmissions();
            inner.PreventNewAdmissions();
        }
        public Task<ExplicitProfileStartupChoices> ListExistingAsync(CancellationToken cancellationToken) =>
            inner.ListExistingAsync(cancellationToken);
        public Task<ExplicitProfileStartupPreparation> CreateDistinctAsync(CancellationToken cancellationToken) =>
            inner.CreateDistinctAsync(cancellationToken);
        public Task<ExplicitProfileStartupPreparation> SelectExistingAsync(string explicitProfileId, CancellationToken cancellationToken) =>
            inner.SelectExistingAsync(explicitProfileId, cancellationToken);
        public Task<ServiceProvider> CreateProviderAsync(ExplicitProfileStartupPreparation? exactPreparedSelection, CancellationToken cancellationToken) =>
            inner.CreateProviderAsync(exactPreparedSelection, cancellationToken);
        public Task JoinAdmittedAsync() => inner.JoinAdmittedAsync();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class InitialPreparationStartupSession(
        ExplicitProfileStartupSession inner,
        ExplicitProfileStartupPreparation? initialPreparation) : IExplicitProfileStartupSession
    {
        public bool IsOpen => inner.IsOpen;
        public bool CanCreateNew => inner.CanCreateNew;
        public string CreationAvailabilityDetail => inner.CreationAvailabilityDetail;
        public ExplicitProfileStartupPreparation? InitialPreparation => initialPreparation;
        public IPlatformServices PhysicalPlatformOwner => inner.PhysicalPlatformOwner;
        public void PreventNewAdmissions() => inner.PreventNewAdmissions();
        public Task<ExplicitProfileStartupChoices> ListExistingAsync(CancellationToken cancellationToken) =>
            inner.ListExistingAsync(cancellationToken);
        public Task<ExplicitProfileStartupPreparation> CreateDistinctAsync(CancellationToken cancellationToken) =>
            inner.CreateDistinctAsync(cancellationToken);
        public Task<ExplicitProfileStartupPreparation> SelectExistingAsync(string explicitProfileId, CancellationToken cancellationToken) =>
            inner.SelectExistingAsync(explicitProfileId, cancellationToken);
        public Task<ServiceProvider> CreateProviderAsync(ExplicitProfileStartupPreparation? exactPreparedSelection, CancellationToken cancellationToken) =>
            inner.CreateProviderAsync(exactPreparedSelection, cancellationToken);
        public Task JoinAdmittedAsync() => inner.JoinAdmittedAsync();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class AppHost : IAsyncDisposable
    {
        private readonly IDisposable locatorScope;
        private readonly Func<string?, ServiceProvider>? previousServiceFactory;
        private readonly Func<string?, IExplicitProfileStartupSession?>? previousStartupFactory;
        private readonly string? previousTapalHome;
        private readonly ExplicitProfileStartupSession? startupSession;
        private readonly ServiceProvider? services;
        private Exception? expectedCloseFault;

        public Tapal.App.App App { get; }
        public void AllowExpectedCloseFault(Exception fault) => expectedCloseFault ??= fault;
        public IClassicDesktopStyleApplicationLifetime Lifetime { get; }
        public ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy DesktopProxy { get; }
        public MainWindowViewModel ViewModel =>
            ReadField(App, "mainViewModel") as MainWindowViewModel
            ?? throw new XunitException("App MainWindowViewModel was not created.");
        public ServiceProvider Services => services ?? throw new XunitException("Provider missing.");
        public IPlatformServices ProfilePlatform =>
            Services.GetRequiredService<IPlatformServices>();
        public Window MainWindow => Lifetime.MainWindow ?? throw new XunitException("MainWindow missing.");

        private AppHost(
            IDisposable locatorScope,
            Func<string?, ServiceProvider>? previousServiceFactory,
            Func<string?, IExplicitProfileStartupSession?>? previousStartupFactory,
            string? previousTapalHome,
            ExplicitProfileStartupSession? startupSession,
            ServiceProvider? services,
            Tapal.App.App app,
            IClassicDesktopStyleApplicationLifetime lifetime,
            ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy proxy)
        {
            this.locatorScope = locatorScope;
            this.previousServiceFactory = previousServiceFactory;
            this.previousStartupFactory = previousStartupFactory;
            this.previousTapalHome = previousTapalHome;
            this.startupSession = startupSession;
            this.services = services;
            App = app;
            Lifetime = lifetime;
            DesktopProxy = proxy;
        }

        public static async Task<AppHost> CreatePreparedAsync(string root, LocalDevelopmentPlatformServices physicalPlatform)
        {
            var session = new ExplicitProfileStartupSession(physicalPlatform, physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
            var prep = await session.CreateDistinctAsync(CancellationToken.None);
            await session.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            var services = await session.CreateProviderAsync(prep, CancellationToken.None);
            await session.JoinAdmittedAsync();

            return LaunchCore(root, session, services, startupFactory: null);
        }

        public static Task<AppHost> LaunchWithStartupFactoryAsync(string root, Func<string?, IExplicitProfileStartupSession?> startupFactory) =>
            Task.FromResult(LaunchCore(root, session: null, services: null, startupFactory));

        private static AppHost LaunchCore(
            string root,
            ExplicitProfileStartupSession? session,
            ServiceProvider? services,
            Func<string?, IExplicitProfileStartupSession?>? startupFactory)
        {
            var (scope, app) = ComposerOrdinaryCloseEndTests.EnterAvaloniaAppScope();
            var prevService = Tapal.App.App.ServiceProviderFactory;
            var prevStartup = Tapal.App.App.ProfileStartupFactory;
            var prevHome = Environment.GetEnvironmentVariable("TAPAL_HOME");

            try
            {
                app.Initialize();

                var lifetime = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy>();
                var proxy = (ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy)(object)lifetime;
                app.ApplicationLifetime = lifetime;

                Tapal.App.App.ProfileStartupFactory = startupFactory;
                Tapal.App.App.ServiceProviderFactory = services is null ? null : _ => services;
                Environment.SetEnvironmentVariable("TAPAL_HOME", root);

                app.OnFrameworkInitializationCompleted();
                return new AppHost(scope, prevService, prevStartup, prevHome, session, services, app, lifetime, proxy);
            }
            catch
            {
                Tapal.App.App.ServiceProviderFactory = prevService;
                Tapal.App.App.ProfileStartupFactory = prevStartup;
                Environment.SetEnvironmentVariable("TAPAL_HOME", prevHome);
                scope.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Exception? firstUnexpected = null;
            try
            {
                if (ReadField(App, "shutdownTask") is Task<bool> running)
                    try { await running; } catch { }
                if (ReadField(App, "mainViewModel") is MainWindowViewModel vm)
                {
                    try { await vm.DisposeAsync(); }
                    catch (Exception error) when (ReferenceEquals(error, expectedCloseFault)) { }
                    catch (Exception error) { firstUnexpected ??= error; }
                }
                if (ReadField(App, "services") is ServiceProvider svc)
                {
                    try
                    {
                        if (svc.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attach)
                            await attach.CloseComposerRecoveryAttachmentOutputsAsync();
                    }
                    catch { }
                    try
                    {
                        if (svc.GetService<IProfileMutationDomainLifetime>() is { } dom)
                            await dom.CloseProfileMutationDomainAsync();
                    }
                    catch { }
                    try
                    {
                        if (svc.GetService<IProfileDocumentMutationBindingLifetime>() is { } doc)
                            await doc.CloseProfileDocumentBindingsAsync();
                    }
                    catch { }
                    try { await svc.DisposeAsync(); }
                    catch (Exception error) when (ReferenceEquals(error, expectedCloseFault) ||
                        (expectedCloseFault is not null && error.GetType() == expectedCloseFault.GetType() &&
                         error.Message == expectedCloseFault.Message)) { }
                    catch (Exception error) { firstUnexpected ??= error; }
                }
                if (startupSession is not null)
                {
                    try { await startupSession.DisposeAsync(); }
                    catch (Exception error) { firstUnexpected ??= error; }
                }
            }
            finally
            {
                Tapal.App.App.ServiceProviderFactory = previousServiceFactory;
                Tapal.App.App.ProfileStartupFactory = previousStartupFactory;
                Environment.SetEnvironmentVariable("TAPAL_HOME", previousTapalHome);
                locatorScope.Dispose();
            }
            if (firstUnexpected is not null)
                ExceptionDispatchInfo.Capture(firstUnexpected).Throw();
        }
    }
}
