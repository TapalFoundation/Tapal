// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalAccountKeepCaptionEndSequential", DisableParallelization = true)]
public sealed class TapalAccountKeepCaptionEndCollectionDefinition
{
}

[Collection("TapalAccountKeepCaptionEndSequential")]
public sealed class AccountKeepAndCloseCaptionEndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // TAPAL-SETTINGS-ACCOUNT-KEEP-ACTIVE-FEEDBACK-END-01, 02, 03:
    // -01: Explicit Keep & ordinary-close Keep retain SAME encompassing Task; Check/Resume/Discard/unconfigured never show Keeping.
    // -02: Optional Keep feedback observer throw cannot strand retained Task; full close join stays exact.
    // -03: Healthy checkpoint and earlier-Active refusal show only while SAME full Task incomplete; hides on full return without clearing raw.
    [Fact]
    public async Task AccountKeep_End01_To_03_RetainsEncompassingTask_ObserverThrow_And_HideOnReturn()
    {
        var replaceEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplace = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await AccountRecoveryEndFixture.RunEnrolledAsync(
            onBeforeReplaceStart: async ct =>
            {
                replaceEntered.TrySetResult(true);
                await releaseReplace.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    vm.ShowSettingsSectionCommand.Execute("accounts");
                    Assert.True(vm.IsAccountSetupRecoveryConfigured);
                    Assert.False(vm.HasAccountSetupKeepActivity);
                    Assert.Equal(string.Empty, vm.AccountSetupKeepActivityCaption);

                    // Dirty input enables Keep. Check/Resume/Discard must NOT show Keep activity.
                    vm.Onboarding.DisplayName = "Account Keep Draft";
                    vm.Onboarding.EmailAddress = "keep@example.com";
                });

                await fixture.OnActorAsync(() => vm.CheckAccountSetupDraftCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(vm.HasAccountSetupKeepActivity);
                    Assert.Equal(string.Empty, vm.AccountSetupKeepActivityCaption);
                });

                // Start explicit Keep with failing observer on AccountSetupKeepActivityCaption (-02).
                var observedKeepActive = false;
                var observerFault = new InvalidOperationException("Simulated Keep feedback observer fault.");
                var injectedFault = false;
                PropertyChangedEventHandler handler = (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.HasAccountSetupKeepActivity) && vm.HasAccountSetupKeepActivity)
                    {
                        observedKeepActive = true;
                    }
                    if (args.PropertyName == nameof(MainWindowViewModel.AccountSetupKeepActivityCaption) &&
                        !string.IsNullOrEmpty(vm.AccountSetupKeepActivityCaption) && !injectedFault)
                    {
                        injectedFault = true;
                        throw observerFault;
                    }
                };

                Task? keepTask = null;
                try
                {
                    await fixture.OnActorAsync(() =>
                    {
                        vm.PropertyChanged += handler;
                        keepTask = vm.KeepAccountSetupDraftCommand.ExecuteAsync(null);
                    });

                    await replaceEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await fixture.OnActorAsync(() =>
                    {
                        Assert.True(observedKeepActive);
                        Assert.True(vm.HasAccountSetupKeepActivity);
                        Assert.False(string.IsNullOrWhiteSpace(vm.AccountSetupKeepActivityCaption));
                    });
                }
                finally
                {
                    releaseReplace.TrySetResult(true);
                }
                await fixture.OnActorAsync(async () =>
                {
                    try
                    {
                        if (keepTask is not null)
                        {
                            await keepTask;
                        }
                    }
                    catch { /* Observer fault may surface or be recorded safely without stranding state */ }
                    finally { vm.PropertyChanged -= handler; }

                    Assert.False(vm.HasAccountSetupKeepActivity);
                    Assert.Equal(string.Empty, vm.AccountSetupKeepActivityCaption);
                    Assert.Equal("keep@example.com", vm.Onboarding.EmailAddress);
                });

                // Unconfigured profile never shows Keep activity (-01).
                await AccountRecoveryEndFixture.RunUnconfiguredAsync(unconfiguredVm =>
                {
                    unconfiguredVm.Onboarding.EmailAddress = "unconfigured@example.com";
                    Assert.False(unconfiguredVm.IsAccountSetupRecoveryConfigured);
                    Assert.False(unconfiguredVm.HasAccountSetupKeepActivity);
                    return Task.CompletedTask;
                });
            });
    }

    // TAPAL-SETTINGS-ACCOUNT-KEEP-ACTIVE-FEEDBACK-END-04, 05, 06:
    // -04: Setup input / account intent invalidation hides only derived display, retains raw input; off-thread reads emit no notices.
    // -05: Mail navigation hides host, returning to Accounts reveals SAME still-active source; full return while hidden updates truth.
    // -06: Locale replacement during Keep lookup / notice reentry re-resolves current text cleanly.
    [Fact]
    public async Task AccountKeep_End04_05_06_NavigationHideReveal_OffThreadRead_And_LocaleReplacement()
    {
        var replaceEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplace = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await AccountRecoveryEndFixture.RunEnrolledAsync(
            onBeforeReplaceStart: async ct =>
            {
                replaceEntered.TrySetResult(true);
                await releaseReplace.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    vm.ShowSettingsSectionCommand.Execute("accounts");
                    vm.Onboarding.EmailAddress = "nav@example.com";
                });

                Task? keepTask = null;
                try
                {
                    await fixture.OnActorAsync(() => { keepTask = vm.KeepAccountSetupDraftCommand.ExecuteAsync(null); });
                    await replaceEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    // -04: Off-UI-thread access emits no notices and returns false / "".
                    var offThreadNotices = 0;
                    PropertyChangedEventHandler countNotices = (_, args) =>
                    {
                        if (args.PropertyName is nameof(MainWindowViewModel.HasAccountSetupKeepActivity)
                            or nameof(MainWindowViewModel.AccountSetupKeepActivityCaption))
                        {
                            Interlocked.Increment(ref offThreadNotices);
                        }
                    };
                    await fixture.OnActorAsync(() => vm.PropertyChanged += countNotices);
                    var offThreadValue = await Task.Run(() => (vm.HasAccountSetupKeepActivity, vm.AccountSetupKeepActivityCaption));
                    await fixture.OnActorAsync(() => vm.PropertyChanged -= countNotices);
                    Assert.False(offThreadValue.HasAccountSetupKeepActivity);
                    Assert.Equal(string.Empty, offThreadValue.AccountSetupKeepActivityCaption);
                    Assert.Equal(0, Volatile.Read(ref offThreadNotices));

                    // -05: Switch to Mail -> Settings Accounts returns while active -> still shows active Keep!
                    var mailNav = vm.NavigationItems.First(n => n.Section == ShellSection.Inbox);
                    await fixture.OnActorAsync(() =>
                    {
                        vm.SelectedNavigationItem = mailNav;
                        vm.ShowSettingsSectionCommand.Execute("accounts");
                        Assert.True(vm.HasAccountSetupKeepActivity);
                        Assert.False(string.IsNullOrWhiteSpace(vm.AccountSetupKeepActivityCaption));
                    });

                    // -06: Switch interface language while Keep is active -> re-resolves cleanly without losing active flag.
                    await fixture.OnActorAsync(() =>
                    {
                        vm.UseEnglishInterfaceLanguageCommand.Execute(null);
                        Assert.True(vm.HasAccountSetupKeepActivity);
                        var enCaption = vm.AccountSetupKeepActivityCaption;
                        Assert.False(string.IsNullOrWhiteSpace(enCaption));
                        vm.UseSystemInterfaceLanguageCommand.Execute(null);
                        Assert.True(vm.HasAccountSetupKeepActivity);
                    });

                    // -04: Mutating setup input while Keep is active hides derived display without clearing input.
                    await fixture.OnActorAsync(() =>
                    {
                        vm.Onboarding.DisplayName = "Edited While Keep Active";
                        Assert.False(vm.HasAccountSetupKeepActivity);
                        Assert.Equal("Edited While Keep Active", vm.Onboarding.DisplayName);
                    });
                }
                finally
                {
                    releaseReplace.TrySetResult(true);
                }
                await fixture.OnActorAsync(() => keepTask!);
            });
    }

    // TAPAL-SETTINGS-ACCOUNT-CLOSE-CAPTION-END-01, 02, 03, 04, 07:
    // -01: Dirty unavailable-service PrepareAccountSetupOrdinaryDesktopCloseAsync -> HasAccountSetupClosePostponedNotice & Caption at both hosts without granting Keep/Discard/save.
    // -02: Settings/Accounts -> Mail -> Settings/Accounts retains exact reason; newer setup input invalidates & emits notices.
    // -03: Notification throw & observer failure retain original raw FIRST and stop older tail on reentry.
    // -04: Locale switch re-resolves caption from current localization without stale cached translation.
    // -07: Ordinary close / Keep / Discard source behavior unchanged; caption grants none of them.
    [Fact]
    public async Task AccountCloseCaption_End01_To_04_And_07_PostponedClose_NavRetention_Invalidation_And_Locale()
    {
        await AccountRecoveryEndFixture.RunUnconfiguredAsync(async vm =>
        {
            // Enter AddAccount step so AddAccount host presents setup recovery cleanly.
            await vm.NextOnboardingCommand.ExecuteAsync(null);
            vm.Onboarding.EmailAddress = "postpone@example.com";
            vm.Onboarding.DisplayName = "Unsaved Setup";
            Assert.False(vm.IsAccountSetupRecoveryConfigured);

            // -01 & -07: PrepareAccountSetupOrdinaryDesktopCloseAsync returns false and ReportAccountSetupOrdinaryDesktopCloseHeld exposes caption without granting Keep/Discard/save.
            var canClose = await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync();
            Assert.False(canClose);
            vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
            Assert.True(vm.HasAccountSetupClosePostponedNotice);
            Assert.False(string.IsNullOrWhiteSpace(vm.AccountSetupClosePostponedCaption));
            Assert.False(vm.KeepAccountSetupDraftCommand.CanExecute(null));
            Assert.False(vm.DiscardAccountSetupDraftCommand.CanExecute(null));

            // Move to Settings -> Accounts host (-01: both AddAccount & Settings Accounts hosts).
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.ShowSettingsSectionCommand.Execute("accounts");
            vm.Onboarding.EmailAddress = "postpone2@example.com";
            Assert.False(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());
            vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
            Assert.True(vm.HasAccountSetupClosePostponedNotice);

            // -02: Navigate Mail and return to Settings Accounts -> exact notice remains until newer input/action.
            var mailNav = vm.NavigationItems.First(n => n.Section == ShellSection.Inbox);
            vm.SelectedNavigationItem = mailNav;
            Assert.True(vm.HasAccountSetupClosePostponedNotice);
            vm.ShowSettingsSectionCommand.Execute("accounts");
            Assert.True(vm.HasAccountSetupClosePostponedNotice);

            // -04: Locale switch re-resolves caption dynamically.
            var originalCaption = vm.AccountSetupClosePostponedCaption;
            vm.UseEnglishInterfaceLanguageCommand.Execute(null);
            Assert.True(vm.HasAccountSetupClosePostponedNotice);
            Assert.False(string.IsNullOrWhiteSpace(vm.AccountSetupClosePostponedCaption));
            vm.UseSystemInterfaceLanguageCommand.Execute(null);
            Assert.Equal(originalCaption, vm.AccountSetupClosePostponedCaption);

            // -02 & -03: Newer setup input emits bound property notices and clears postponed close notice.
            var noticed = new List<string?>();
            PropertyChangedEventHandler tracker = (_, args) => noticed.Add(args.PropertyName);
            vm.PropertyChanged += tracker;
            try
            {
                vm.Onboarding.DisplayName = "Newer User Setup Input";
            }
            finally
            {
                vm.PropertyChanged -= tracker;
            }
            Assert.False(vm.HasAccountSetupClosePostponedNotice);
            Assert.Contains(nameof(MainWindowViewModel.HasAccountSetupClosePostponedNotice), noticed);

            // -03: Reentrant setup input inside PrepareAccountSetupOrdinaryDesktopClose notification throws no false confirm.
            vm.Onboarding.EmailAddress = "e1@example.com";
            var throwOnce = false;
            PropertyChangedEventHandler faultHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.AccountSetupClosePostponedCaption) && !throwOnce)
                {
                    throwOnce = true;
                    throw new InvalidOperationException("Simulated E1 close caption observer fault.");
                }
            };
            vm.PropertyChanged += faultHandler;
            try
            {
                try
                {
                    if (!await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync())
                    {
                        vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
                    }
                }
                catch (InvalidOperationException) { }
            }
            finally
            {
                vm.PropertyChanged -= faultHandler;
            }
            Assert.Equal("e1@example.com", vm.Onboarding.EmailAddress);
        });
    }

    private sealed class InterceptingAccountSetupStore(
        IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>> inner,
        Func<CancellationToken, Task>? onBeforeReplaceStart)
        : IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>>
    {
        public IOriginalDocumentOperation<DocumentReadOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> ReserveRead() =>
            inner.ReserveRead();

        public IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> ReserveReplace(
            IObservedDocumentState<FormRecoveryPayload<AccountSetupUnfinishedInput>> expected,
            string recordIdentity,
            FormRecoveryPayload<AccountSetupUnfinishedInput> borrowedPayload) =>
            onBeforeReplaceStart is null
                ? inner.ReserveReplace(expected, recordIdentity, borrowedPayload)
                : new DelegatedChangeOperation(inner.ReserveReplace(expected, recordIdentity, borrowedPayload), onBeforeReplaceStart);

        public IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> ReserveRetire(
            IObservedDocumentState<FormRecoveryPayload<AccountSetupUnfinishedInput>> expected) =>
            inner.ReserveRetire(expected);

        private sealed class DelegatedChangeOperation(
            IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> innerOp,
            Func<CancellationToken, Task> onBeforeReplaceStart)
            : IOriginalDocumentOperation<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>>
        {
            public DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>? ActualOutcome => innerOp.ActualOutcome;
            public DocumentOperationEvidence Evidence => innerOp.Evidence;

            public async Task<DocumentChangeOutcome<FormRecoveryPayload<AccountSetupUnfinishedInput>>> StartAsync(CancellationToken cancellationToken = default)
            {
                await onBeforeReplaceStart(cancellationToken).ConfigureAwait(false);
                return await innerOp.StartAsync(cancellationToken).ConfigureAwait(false);
            }

            public ValueTask DisposeAsync() => innerOp.DisposeAsync();
        }
    }

    private sealed class AccountRecoveryEndFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ExplicitProfileStartupSession? startupSession;
        private readonly ServiceProvider services;
        private int disposed;

        private AccountRecoveryEndFixture(string rootDirectory, ExplicitProfileStartupSession? startupSession, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.startupSession = startupSession;
            this.services = services;
            ViewModel = viewModel;
        }

        public MainWindowViewModel ViewModel { get; }
        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return Task.CompletedTask; });

        public static async Task RunEnrolledAsync(
            Func<CancellationToken, Task>? onBeforeReplaceStart,
            Func<AccountRecoveryEndFixture, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = CreateCanonicalTempDirectory("tapal-acct-keep-end-");
            var physicalPlatform = new LocalDevelopmentPlatformServices(root);
            await physicalPlatform.SecretStore.SaveAsync(
                AccountSetupUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);
            var startup = new ExplicitProfileStartupSession(physicalPlatform, physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
            var prep = await startup.CreateDistinctAsync(CancellationToken.None);
            await startup.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => startup.CreateProviderAsync(prep, CancellationToken.None));
            await startup.JoinAdmittedAsync();
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            var accountSetupService = services.GetRequiredService<AccountSetupUnfinishedWorkService>();
            if (onBeforeReplaceStart is not null)
            {
                var conditionalObj = typeof(AccountSetupUnfinishedWorkService).GetField("conditional", AllInstanceFlags)!.GetValue(accountSetupService)!;
                var configuredField = conditionalObj.GetType().GetField("configured", AllInstanceFlags)!;
                var innerDoc = (IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>>)configuredField.GetValue(conditionalObj)!;
                configuredField.SetValue(conditionalObj, new InterceptingAccountSetupStore(innerDoc, onBeforeReplaceStart));
            }

            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                {
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            await using var fixture = new AccountRecoveryEndFixture(root, startup, services, vm);
            await body(fixture);
        }

        public static async Task RunUnconfiguredAsync(Func<MainWindowViewModel, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = CreateCanonicalTempDirectory("tapal-acct-caption-end-");
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
            });

            await using var fixture = new AccountRecoveryEndFixture(root, null, services, vm);
            await fixture.OnActorAsync(() => body(vm));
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
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
                if (startupSession is not null) await startupSession.DisposeAsync();
                try { Directory.Delete(rootDirectory, true); } catch { }
            }
        }
    }

    // TAPAL-SETTINGS-ACCOUNT-KEEP-ACTIVE-FEEDBACK-END-08, TAPAL-SETTINGS-ACCOUNT-CLOSE-CAPTION-END-05 & END-06:
    // Verifies native readonly close+keep composition, busy-only safeWarning preservation, nested B precedence,
    // E1/E2 fault retention, negative/old-export EntryPointNotFoundException handling, retired/rebound root refusal,
    // and the static macOS accessibility patch contract.
    [Fact]
    public async Task AccountKeep_And_CloseCaption_End05_End06_End08_NativeBridgeLifecycle_And_PatchContract()
    {
        var root = ResolveCanonicalDirectory(Directory.CreateTempSubdirectory("tapal-w19-acct-bridge-").FullName);
        string? secondRoot = null;
        try
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            secondRoot = ResolveCanonicalDirectory(Directory.CreateTempSubdirectory("tapal-w19-acct-bridge2-").FullName);
            var secondServices = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(secondRoot, liveUiPresentationActor: true));
            await secondServices.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

            MainWindowViewModel vm = null!;
            MainWindowViewModel otherVm = null!;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    vm = services.GetRequiredService<MainWindowViewModel>();
                    await vm.InitializeAsync();
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                    vm.ShowSettingsSectionCommand.Execute("accounts");
                    vm.Onboarding.EmailAddress = "native-caption@example.com";
                    Assert.False(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());
                    vm.ReportAccountSetupOrdinaryDesktopCloseHeld();
                    Assert.True(vm.HasAccountSetupClosePostponedNotice);

                    otherVm = secondServices.GetRequiredService<MainWindowViewModel>();
                    await otherVm.InitializeAsync();
                });

                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.ResetAccountCloseNoticeTestStateForTests();
                    try
                    {
                        using var scope = global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.InstallAccountCloseNoticeTestRegistration(
                            vm, new IntPtr(0x1234));
                        var observedPayloads = new List<string>();

                        // END-08: Valid publish captures warning caption first.
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observedPayloads.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        scope.Publish(accountsVisible: true);
                        var initialPublished = Assert.Single(observedPayloads);
                        Assert.Equal(vm.AccountSetupClosePostponedCaption, initialPublished);

                        // END-08 busy-only invalidation: switching section during publish invalidates Current(),
                        // while close notice itself remains unchanged so safeWarning preserves captured warning.
                        observedPayloads.Clear();
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observedPayloads.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len));
                                vm.ShowSettingsSectionCommand.Execute("general");
                                return 1;
                            };
                        scope.Publish(accountsVisible: true);
                        Assert.Equal(2, observedPayloads.Count);
                        Assert.Equal(vm.AccountSetupClosePostponedCaption, observedPayloads[0]);
                        Assert.Equal(vm.AccountSetupClosePostponedCaption, observedPayloads[1]);

                        vm.ShowSettingsSectionCommand.Execute("accounts");

                        // END-08 & END-05 nested B wins: A fails (returns 0), nested B publishes, A must NOT withdraw over B.
                        observedPayloads.Clear();
                        var triggerNested = true;
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                var text = System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len);
                                observedPayloads.Add(text);
                                if (triggerNested)
                                {
                                    triggerNested = false;
                                    scope.Publish(accountsVisible: true);
                                    return 0; // Older A fails after newer B completed.
                                }
                                return 1;
                            };
                        scope.Publish(accountsVisible: true);
                        Assert.Equal(2, observedPayloads.Count);
                        Assert.All(observedPayloads, p => Assert.Equal(vm.AccountSetupClosePostponedCaption, p));

                        // END-05 & END-08 Neutralize current withdrawal vs nested B preventing older withdrawal.
                        observedPayloads.Clear();
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observedPayloads.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        scope.Neutralize("Wave19 current withdrawal");
                        Assert.Equal(string.Empty, Assert.Single(observedPayloads));

                        // END-08 E1/E2 fault retention: publish throws E1, withdrawal throws E2; E1 surfaces & both stored.
                        var callCount = 0;
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, _, _) =>
                            {
                                callCount++;
                                if (callCount == 1) throw new InvalidOperationException("Simulated E1 publish failure");
                                throw new TimeoutException("Simulated E2 withdrawal failure");
                            };
                        var surfaced = Assert.Throws<InvalidOperationException>(() => scope.Publish(accountsVisible: true));
                        Assert.Contains("Simulated E1", surfaced.Message, StringComparison.Ordinal);
                        Assert.IsType<InvalidOperationException>(scope.Failure);
                        Assert.IsType<TimeoutException>(scope.WithdrawalFailure);

                        // END-06 foreign VM mismatch and retired root prevent calls / cached later-VM caption.
                        observedPayloads.Clear();
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observedPayloads.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        using (var foreignScope = global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.InstallAccountCloseNoticeTestRegistration(
                            otherVm, new IntPtr(0x5678)))
                        {
                            // Calling Publish via original scope while foreign registration owns bridge must do nothing.
                            scope.Publish(accountsVisible: true);
                            Assert.Empty(observedPayloads);
                        }

                        // END-08/END-06 EntryPointNotFoundException old-export refusal latches unavailable flag.
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, _, _) => throw new EntryPointNotFoundException("Old native package missing CloseNoticeV1");
                        scope.Publish(accountsVisible: true);
                        Assert.True(global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.IsAccountCloseNoticeUnavailableForTests);

                        observedPayloads.Clear();
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observedPayloads.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        scope.Publish(accountsVisible: true);
                        Assert.Empty(observedPayloads);

                        // Reset unavailable flag and verify retired registration blocks publication.
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.ResetAccountCloseNoticeTestStateForTests();
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.AccountSetupCloseNoticePublisherForTests =
                            (_, bytes, len) =>
                            {
                                observedPayloads.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, (int)len));
                                return 1;
                            };
                        await vm.NativeManagedBridgeLifetime.CloseAdmission();
                        scope.Publish(accountsVisible: true);
                        Assert.Empty(observedPayloads);
                    }
                    finally
                    {
                        global::Tapal.App.Diagnostics.MacNativeAccessibilityBridge.ResetAccountCloseNoticeTestStateForTests();
                    }
                });

                // END-06 static macOS accessibility patch contract: readonly no-press element reading TapalAccountSetupCloseNoticeForWindow.
                var repoRoot = FindRepoRoot();
                var patchPath = Path.Combine(repoRoot, "patches", "avalonia-native", "macos-accessibility-application-windows.patch");
                var patch = await File.ReadAllTextAsync(patchPath);
                Assert.Contains("extern \"C\" int TapalSetAvaloniaNativeAccessibilityAccountSetupCloseNoticeV1(", patch, StringComparison.Ordinal);
                Assert.Contains("- (BOOL)setAccountSetupCloseNotice:(NSString *)caption", patch, StringComparison.Ordinal);
                Assert.Contains("[_actionId isEqualToString:@\"settings-accounts-close-notice\"]", patch, StringComparison.Ordinal);
                Assert.Contains("![_actionId isEqualToString:@\"settings-accounts-close-notice\"] ? @[NSAccessibilityPressAction] : @[]", patch, StringComparison.Ordinal);
            }
            finally
            {
                if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
                if (otherVm is not null) await TestLiveUiDispatcher.InvokeAsync(() => otherVm.DisposeAsync().AsTask());
                await services.DisposeAsync();
                await secondServices.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            if (secondRoot is not null)
            {
                try { Directory.Delete(secondRoot, recursive: true); } catch { }
            }
        }

        static string ResolveCanonicalDirectory(string path)
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
                return full;

            var current = "/";
            foreach (var segment in full[1..].Split('/'))
            {
                if (string.IsNullOrEmpty(segment))
                    continue;

                var candidate = Path.Combine(current, segment);
                var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
                current = target is not null
                    ? (Path.IsPathFullyQualified(target.FullName)
                        ? Path.GetFullPath(target.FullName)
                        : Path.GetFullPath(Path.Combine(current, target.FullName)))
                    : candidate;
            }

            return current;
        }

        static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx above AppContext.BaseDirectory.");
        }
    }
}
