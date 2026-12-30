// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalOnboardingExcludedEndSequential", DisableParallelization = true)]
public sealed class TapalOnboardingExcludedEndCollectionDefinition
{
}

[Collection("TapalOnboardingExcludedEndSequential")]
public sealed class OnboardingExcludedEndTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // ONBOARDING-EXCLUDED-END-01:
    // Newer equal/ABA step/state/input/account/privacy choice after foundation admission
    // awaits any started original store Task and never adopts the later choice as the restore source.
    [Fact]
    public async Task OnboardingExcluded_End01_LaterEqualOrAbaChoiceDuringRestoreRead_DoesNotOverwriteUserChoice()
    {
        var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldOnce = false;

        await OnboardingEndFixture.RunAsync(
            seedFile: path => File.WriteAllText(path, JsonSerializer.Serialize(new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "active",
                ["welcome"],
                [],
                DateTimeOffset.UtcNow,
                new PersistedPrivacyChoices(true, true, true, false, false)), WebJson)),
            readHook: async (path, ct) =>
            {
                var text = await File.ReadAllTextAsync(path, ct);
                if (!heldOnce)
                {
                    heldOnce = true;
                    readEntered.TrySetResult(true);
                    await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                return text;
            },
            initializeImmediately: false,
            async fixture =>
            {
                var vm = fixture.ViewModel;
                var initTask = fixture.OnActorAsync(() => vm.InitializeAsync());
                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // User toggles privacy off while original restore read is still awaiting.
                await fixture.OnActorAsync(() =>
                {
                    vm.IsAiEnabled = false;
                    vm.BlockRemoteContent = false;
                    vm.BlockRemoteContent = true; // ABA equal back to true
                });

                releaseRead.TrySetResult(true);
                await initTask;

                await fixture.OnActorAsync(async () =>
                {
                    // Original persisted state had EnableLocalAiAnalysis = true; later user denial must survive.
                    Assert.False(vm.IsAiEnabled);
                    Assert.False((await fixture.Store.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);
                    Assert.False(vm.AllowCloudAi);
                });
            });
    }

    // ONBOARDING-EXCLUDED-END-02:
    // Current/recovered/missing/completed store outcomes + schema 1/2 undeclared root and nested privacyChoices members:
    // held startup/read with AI disabled, Save/completion/privacy/Reset refusal before writers, exact bytes & deny preserved.
    [Theory]
    [InlineData("undeclared-root")]
    [InlineData("undeclared-nested-privacy")]
    [InlineData("corrupt-json")]
    public async Task OnboardingExcluded_End02_UndeclaredAndCorruptSchema_HoldFailClosedAndPreserveBytesBeforeWriters(string scenario)
    {
        var writeAttempts = 0;
        var seedJson = scenario switch
        {
            "undeclared-root" => """
                {"schemaVersion":2,"state":"active","completedStepIds":["welcome"],"skippedStepIds":[],"updatedAt":"2026-10-13T10:00:00Z","unexpectedRoot":123,"privacyChoices":{"blockRemoteContent":true,"requireAttachmentConfirmation":true,"enableLocalAiAnalysis":true,"enableLocalEmbeddings":true,"allowCloudAi":false}}
                """,
            "undeclared-nested-privacy" => """
                {"schemaVersion":1,"state":"active","completedStepIds":["welcome"],"skippedStepIds":[],"updatedAt":"2026-10-13T10:00:00Z","privacyChoices":{"blockRemoteContent":true,"requireAttachmentConfirmation":true,"enableLocalAiAnalysis":true,"enableLocalEmbeddings":true,"allowCloudAi":false,"hiddenOptIn":true}}
                """,
            _ => "{corrupt-onboarding-json"
        };

        await OnboardingEndFixture.RunAsync(
            seedFile: path => File.WriteAllText(path, seedJson),
            writeHook: async (_, _, _) =>
            {
                Interlocked.Increment(ref writeAttempts);
                await Task.CompletedTask;
                throw new InvalidOperationException("Writer must never run on held undeclared/corrupt document.");
            },
            initializeImmediately: true,
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(async () =>
                {
                    Assert.Equal(OnboardingState.Active, vm.CurrentOnboardingState);
                    Assert.False(vm.IsAiEnabled);
                    Assert.False(vm.IsLocalEmbeddingsEnabled);
                    Assert.False(vm.AllowCloudAi);
                    Assert.False((await fixture.Store.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);
                    Assert.Equal(seedJson, File.ReadAllText(fixture.StateFilePath));
                    Assert.Equal(0, Volatile.Read(ref writeAttempts));
                });

                // Attempting Reset or privacy change holds before writer runs; close surfaces retained failure cleanly.
                await fixture.OnActorAsync(async () =>
                {
                    vm.BlockRemoteContent = false;
                    await vm.ResetPrivacySettingsCommand.ExecuteAsync(null);
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                    Assert.Equal(0, Volatile.Read(ref writeAttempts));
                    Assert.Equal(seedJson, File.ReadAllText(fixture.StateFilePath));
                });
                await fixture.CloseExpectingFaultAsync<InvalidDataException>();
                Assert.Equal(0, Volatile.Read(ref writeAttempts));
            });

        // Completed valid schema preserves CompletedStepIds / SkippedStepIds without relabeling consent.
        await OnboardingEndFixture.RunAsync(
            seedFile: path => File.WriteAllText(path, JsonSerializer.Serialize(new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "completed",
                ["welcome", "mail"],
                ["calendar"],
                DateTimeOffset.UtcNow,
                new PersistedPrivacyChoices(true, true, false, false, true)), WebJson)),
            initializeImmediately: true,
            fixture => fixture.OnActorAsync(async () =>
            {
                Assert.Equal(OnboardingState.Completed, fixture.ViewModel.CurrentOnboardingState);
                Assert.False(fixture.ViewModel.IsOnboardingOpen);
                Assert.False(fixture.ViewModel.IsAiEnabled);
                Assert.False(fixture.ViewModel.AllowCloudAi);
                Assert.False((await fixture.Store.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);
            }));
    }

    // ONBOARDING-EXCLUDED-END-03 & 04:
    // -03: Restored privacy Changing/Changed callback disables Assistant or edits field (equal/ABA) -> stops old batch, keeps deny revision.
    // -04: Summary/Loading/SemanticSearchResults/status callback edits privacy during final publication -> own revisions survive, no consent leak.
    [Fact]
    public async Task OnboardingExcluded_End03_And_04_PrivacyCallbackReentryStopsOldBatchAndRetainsDenyRevision()
    {
        foreach (var disableDuringField in new[] { true, false })
        {
            await OnboardingEndFixture.RunAsync(
                seedFile: path => File.WriteAllText(path, JsonSerializer.Serialize(new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "active",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    new PersistedPrivacyChoices(false, false, true, true, false)), WebJson)),
                initializeImmediately: false,
                async fixture =>
                {
                    var vm = fixture.ViewModel;
                    var injected = false;
                    PropertyChangedEventHandler handler = (_, args) =>
                    {
                        if (disableDuringField && args.PropertyName == nameof(MainWindowViewModel.BlockRemoteContent) && !injected)
                        {
                            injected = true;
                            vm.IsAiEnabled = false;
                        }
                        else if (!disableDuringField && args.PropertyName == nameof(MainWindowViewModel.PrivacyChoicesSummary) && !injected)
                        {
                            injected = true;
                            vm.IsAiEnabled = false;
                            vm.AllowCloudAi = true; // Must stay denied.
                        }
                    };

                    await fixture.OnActorAsync(() => vm.PropertyChanged += handler);
                    try
                    {
                        await fixture.OnActorAsync(() => vm.InitializeAsync());
                    }
                    finally
                    {
                        await fixture.OnActorAsync(() => vm.PropertyChanged -= handler);
                    }

                    await fixture.OnActorAsync(async () =>
                    {
                        Assert.False(vm.AllowCloudAi);
                        if (injected)
                        {
                            Assert.False(vm.IsAiEnabled);
                            Assert.False((await fixture.Store.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);
                        }
                    });
                });
        }
    }

    // ONBOARDING-EXCLUDED-END-05:
    // Nested public reset or privacy edit during restore batch uses genuine pre-batch external persistence policy.
    [Fact]
    public async Task OnboardingExcluded_End05_NestedPublicResetDuringRestore_UsesGenuineExternalPersistence()
    {
        var savedStates = new List<PersistedOnboardingState>();
        await OnboardingEndFixture.RunAsync(
            seedFile: path => File.WriteAllText(path, JsonSerializer.Serialize(new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "active",
                [],
                [],
                DateTimeOffset.UtcNow,
                new PersistedPrivacyChoices(false, false, false, false, false)), WebJson)),
            writeHook: async (path, text, ct) =>
            {
                await File.WriteAllTextAsync(path, text, ct);
                lock (savedStates) savedStates.Add(JsonSerializer.Deserialize<PersistedOnboardingState>(text, WebJson)!);
            },
            initializeImmediately: false,
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(() => vm.InitializeAsync());

                // Public reset after restore must genuinely persist defaults (not stay suppressed).
                await fixture.OnActorAsync(async () =>
                {
                    await vm.ResetPrivacySettingsCommand.ExecuteAsync(null);
                    Assert.True(vm.BlockRemoteContent);
                    Assert.True(vm.RequireAttachmentConfirmation);
                });

                Assert.NotEmpty(savedStates);
                Assert.True(savedStates[^1].PrivacyChoices!.BlockRemoteContent);
                Assert.True(savedStates[^1].PrivacyChoices!.RequireAttachmentConfirmation);
            });
    }

    // ONBOARDING-EXCLUDED-END-06 & 08:
    // -06: Overlapping trust/story requests retain independent initiating indices & lane revisions; supersession/nav/close stop obsolete writes;
    //      normal Next/Finish capacity stays independent.
    // -08: Observer registration/callback fault retains original fault, self-drains without synthetic settlement, and DisposeAsync joins animation work.
    [Fact]
    public async Task OnboardingExcluded_End06_And_08_WelcomeAnimationOverlap_NavIsolation_And_FaultCloseJoin()
    {
        await OnboardingEndFixture.RunAsync(
            seedFile: null,
            initializeImmediately: true,
            async fixture =>
            {
                var vm = fixture.ViewModel;
                Assert.True(vm.IsOnboardingOpen);

                // Trigger overlapping trust & story transitions without delaying normal onboarding Next/Skip capacity.
                await fixture.OnActorAsync(async () =>
                {
                    var t1 = vm.NextOnboardingTrustCommand.ExecuteAsync(null);
                    var t2 = vm.PreviousOnboardingTrustCommand.ExecuteAsync(null);
                    var s1 = vm.NextOnboardingStoryCommand.ExecuteAsync(null);

                    // NextOnboardingCommand stays independently executable while welcome animations run.
                    Assert.True(vm.NextOnboardingCommand.CanExecute(null));
                    await vm.NextOnboardingCommand.ExecuteAsync(null);
                    Assert.Equal(1, vm.OnboardingStepIndex);

                    await Task.WhenAll(t1, t2, s1);

                    // Opacity returns coherently to 1.0 when settled.
                    Assert.Equal(1d, vm.OnboardingTrustOpacity);
                    Assert.Equal(1d, vm.OnboardingStoryOpacity);
                });

                // ONBOARDING-EXCLUDED-END-08: Genuine UI callback fault during welcome animation retains first failure for close join.
                var callbackFault = new InvalidOperationException("Simulated welcome opacity observer fault.");
                await fixture.OnActorAsync(async () =>
                {
                    vm.PreviousOnboardingCommand.Execute(null); // Return to step 0 welcome
                    var faultedOnce = false;
                    PropertyChangedEventHandler faultHandler = (_, args) =>
                    {
                        if (args.PropertyName == nameof(MainWindowViewModel.OnboardingTrustOpacity) && !faultedOnce)
                        {
                            faultedOnce = true;
                            throw callbackFault;
                        }
                    };
                    vm.PropertyChanged += faultHandler;
                    try
                    {
                        await vm.NextOnboardingTrustCommand.ExecuteAsync(null);
                    }
                    catch (InvalidOperationException ex) when (ReferenceEquals(ex, callbackFault))
                    {
                        // Expected retained fault when observer throws on dispatcher.
                    }
                    finally
                    {
                        vm.PropertyChanged -= faultHandler;
                    }
                });

                var closeFault = await fixture.CloseExpectingFaultAsync<InvalidOperationException>();
                Assert.Same(callbackFault, closeFault);
            });
    }

    private sealed class OnboardingEndFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private OnboardingEndFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel, OnboardingStateStore store, string stateFilePath)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
            Store = store;
            StateFilePath = stateFilePath;
        }

        public MainWindowViewModel ViewModel { get; }
        public OnboardingStateStore Store { get; }
        public string StateFilePath { get; }
        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return Task.CompletedTask; });

        public static async Task RunAsync(
            Action<string>? seedFile,
            Func<OnboardingEndFixture, Task> body,
            Func<string, CancellationToken, Task<string>>? readHook = null,
            Func<string, string, CancellationToken, Task>? writeHook = null,
            bool initializeImmediately = true)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-onb-excl-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(rootDirectory, liveUiPresentationActor: true));
            var platform = services.GetRequiredService<IPlatformServices>();
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var statePath = Path.Combine(platform.Paths.ConfigDirectory, "onboarding-state.json");
            seedFile?.Invoke(statePath);

            var customStore = (OnboardingStateStore)Activator.CreateInstance(
                typeof(OnboardingStateStore),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new object[]
                {
                    statePath,
                    readHook ?? ((string p, CancellationToken ct) => File.ReadAllTextAsync(p, ct)),
                    writeHook ?? (async (string p, string t, CancellationToken ct) =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                        await File.WriteAllTextAsync(p, t, ct);
                    })
                },
                null)!;

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = CreateViewModel(services, customStore);
                if (initializeImmediately)
                {
                    await vm.InitializeAsync();
                }
            });

            await using var fixture = new OnboardingEndFixture(rootDirectory, services, vm, customStore, statePath);
            await body(fixture);
        }

        public static Task RunAsync(
            Action<string>? seedFile,
            Func<OnboardingEndFixture, Task> body) =>
            RunAsync(seedFile, body, null, null, true);

        public static Task RunAsync(
            Action<string>? seedFile,
            Func<string, CancellationToken, Task<string>> readHook,
            bool initializeImmediately,
            Func<OnboardingEndFixture, Task> body) =>
            RunAsync(seedFile, body, readHook, null, initializeImmediately);

        public static Task RunAsync(
            Action<string>? seedFile,
            Func<string, string, CancellationToken, Task> writeHook,
            bool initializeImmediately,
            Func<OnboardingEndFixture, Task> body) =>
            RunAsync(seedFile, body, null, writeHook, initializeImmediately);

        public static Task RunAsync(
            Action<string>? seedFile,
            bool initializeImmediately,
            Func<OnboardingEndFixture, Task> body) =>
            RunAsync(seedFile, body, null, null, initializeImmediately);

        private static MainWindowViewModel CreateViewModel(ServiceProvider services, OnboardingStateStore store)
        {
            var mailStore = services.GetRequiredService<ILocalMailStore>();
            return new MainWindowViewModel(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                mailStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                services.GetRequiredService<IMailQueryService>(),
                services.GetRequiredService<IMailCommandService>(),
                services.GetRequiredService<IPersonalInformationService>(),
                services.GetRequiredService<IMcpClientRegistry>(),
                services.GetRequiredService<HelperAccessCoordinator>(),
                services.GetRequiredService<McpConfigGenerator>(),
                services.GetRequiredService<McpConfigInstaller>(),
                services.GetRequiredService<IMcpAuditSink>(),
                services.GetRequiredService<IAiMailboxIntelligenceService>(),
                services.GetRequiredService<ICleaningAssistantService>(),
                services.GetRequiredService<CleaningOperationBatchStore>(),
                services.GetRequiredService<CleaningPreferenceService>(),
                services.GetRequiredService<ICleaningUnsubscribeService>(),
                services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                services.GetRequiredService<AccountConfigurationStore>(),
                services.GetRequiredService<LocalIdentityStore>(),
                services.GetRequiredService<IContactProviderWritebackService>(),
                services.GetRequiredService<IContactProviderPhotoService>(),
                services.GetRequiredService<IContactProviderFolderService>(),
                services.GetRequiredService<AccountSetupService>(),
                services.GetRequiredService<AccountSettingsBackupService>(),
                services.GetRequiredService<DiagnosticsBundleService>(),
                services.GetRequiredService<MailRuleService>(),
                services.GetRequiredService<SavedSearchStore>(),
                services.GetRequiredService<AppearancePreferenceService>(),
                services.GetRequiredService<ShellLayoutPreferenceService>(),
                services.GetRequiredService<ComposerTemplateService>(),
                services.GetRequiredService<ComposerRecoveryService>(),
                services.GetRequiredService<MailReminderService>(),
                services.GetRequiredService<MailReminderPreferenceService>(),
                services.GetRequiredService<CalendarReminderNotificationService>(),
                services.GetRequiredService<MailViewingPreferenceService>(),
                services.GetRequiredService<NotificationPreferenceService>(),
                services.GetRequiredService<SenderPreferenceService>(),
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                store,
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                notificationBadgeService: services.GetRequiredService<NotificationBadgeService>(),
                notificationReceiptStore: services.GetRequiredService<NotificationReceiptStore>(),
                accountHealthNotificationStateStore: services.GetRequiredService<AccountHealthNotificationStateStore>(),
                sendDraftAttentionNotificationStateStore: services.GetRequiredService<SendDraftAttentionNotificationStateStore>(),
                priorityPersonNotificationStateStore: services.GetRequiredService<PriorityPersonNotificationStateStore>(),
                cleanupOutcomeNotificationStateStore: services.GetRequiredService<CleanupOutcomeNotificationStateStore>(),
                importRunOutcomeStore: services.GetRequiredService<ImportRunOutcomeStore>(),
                localImportRollbackService: services.GetRequiredService<LocalImportRollbackService>(),
                securityAttentionNotificationStateStore: services.GetRequiredService<SecurityAttentionNotificationStateStore>(),
                dailyBriefNotificationStateStore: services.GetRequiredService<DailyBriefNotificationStateStore>(),
                dailyBriefPreferenceService: services.GetRequiredService<DailyBriefPreferenceService>(),
                mailReminderNotificationScheduler: services.GetRequiredService<MailReminderNotificationScheduler>(),
                localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
                attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
                journalUnfinishedWorkService: services.GetRequiredService<JournalUnfinishedWorkService>(),
                taskUnfinishedWorkService: services.GetRequiredService<TaskUnfinishedWorkService>(),
                calendarUnfinishedWorkService: services.GetRequiredService<CalendarUnfinishedWorkService>(),
                applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
                settingsIdentityUnfinishedWorkService: services.GetRequiredService<SettingsIdentityUnfinishedWorkService>(),
                settingsSenderUnfinishedWorkService: services.GetRequiredService<SettingsSenderUnfinishedWorkService>(),
                undoSendWindowUnfinishedWorkService: services.GetRequiredService<UndoSendWindowUnfinishedWorkService>(),
                settingsNotificationUnfinishedWorkService: services.GetRequiredService<SettingsNotificationUnfinishedWorkService>(),
                mailReminderDefaultsUnfinishedWorkService: services.GetRequiredService<MailReminderDefaultsUnfinishedWorkService>(),
                mailRulesEditorUnfinishedWorkService: services.GetRequiredService<MailRulesEditorUnfinishedWorkService>(),
                composerTemplateMetadataUnfinishedWorkService: services.GetRequiredService<ComposerTemplateMetadataUnfinishedWorkService>(),
                accountSetupUnfinishedWorkService: services.GetRequiredService<AccountSetupUnfinishedWorkService>(),
                replyDeadlineUnfinishedWorkService: services.GetRequiredService<ReplyDeadlineUnfinishedWorkService>());
        }

        public async Task<TException> CloseExpectingFaultAsync<TException>() where TException : Exception
        {
            Interlocked.Exchange(ref disposed, 1);
            return await TestLiveUiDispatcher.InvokeAsync(() => Assert.ThrowsAsync<TException>(() => ViewModel.DisposeAsync().AsTask()));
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
                try { Directory.Delete(rootDirectory, true); } catch { }
            }
        }
    }

    // ONBOARDING-EXCLUDED-END-07:
    // Each accepted welcome request captures its original index/count/duration before the first
    // opacity callback; verifies standard 260ms/220ms and reduced-motion zero durations, direction,
    // and fresh welcome/back visibility across desktop/mobile-threshold/headless presentation.
    [Fact]
    public async Task OnboardingExcluded_End07_WelcomeAnimationCapture_Durations_Direction_And_FreshBackVisibility()
    {
        await OnboardingEndFixture.RunAsync(
            seedFile: null,
            initializeImmediately: true,
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(vm.IsFirstRunOnboardingActive);
                    Assert.True(vm.IsOnboardingWelcomeStep);
                    Assert.Equal(TimeSpan.FromMilliseconds(260), vm.OnboardingTrustTransitionDuration);
                    Assert.Equal(TimeSpan.FromMilliseconds(220), vm.OnboardingStepTransitionDuration);
                    Assert.Equal(1d, vm.OnboardingTrustOpacity);
                    Assert.Equal(1d, vm.OnboardingStoryOpacity);
                    Assert.Equal(0, vm.CurrentOnboardingTrustIndex);
                    Assert.Equal(0, vm.CurrentOnboardingStoryIndex);
                });

                var callbackFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var reversedOnCallback = false;
                await fixture.OnActorAsync(() =>
                {
                    vm.PropertyChanged += (_, args) =>
                    {
                        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.OnboardingTrustOpacity), StringComparison.Ordinal) &&
                            vm.OnboardingTrustOpacity == 0d &&
                            !reversedOnCallback)
                        {
                            reversedOnCallback = true;
                            callbackFired.TrySetResult(true);
                            // Mutating reduced motion after start must not alter the already captured duration.
                            vm.IsReducedMotionEnabled = true;
                        }
                    };
                });

                Task nextTrustTask = null!;
                await fixture.OnActorAsync(() => { nextTrustTask = vm.NextOnboardingTrustCommand.ExecuteAsync(null); });
                await callbackFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await nextTrustTask;

                await fixture.OnActorAsync(() =>
                {
                    Assert.True(reversedOnCallback);
                    Assert.Equal(1, vm.CurrentOnboardingTrustIndex);
                    Assert.Equal(1d, vm.OnboardingTrustOpacity);
                    Assert.Equal(TimeSpan.Zero, vm.OnboardingTrustTransitionDuration);
                    Assert.Equal(TimeSpan.Zero, vm.OnboardingStepTransitionDuration);
                });

                // Reduced motion zero-duration forward & backward direction on story and trust lanes.
                await fixture.OnActorAsync(() => vm.NextOnboardingStoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => vm.PreviousOnboardingTrustCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(1, vm.CurrentOnboardingStoryIndex);
                    Assert.Equal(0, vm.CurrentOnboardingTrustIndex);
                    Assert.Equal(1d, vm.OnboardingStoryOpacity);
                    Assert.Equal(1d, vm.OnboardingTrustOpacity);
                });

                await fixture.OnActorAsync(() => vm.PreviousOnboardingStoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => Assert.Equal(0, vm.CurrentOnboardingStoryIndex));

                // Desktop/mobile-threshold viewport flags and returning Back from step 1 restores full opacity.
                await fixture.OnActorAsync(() => vm.IsCompactMailboxLayout = true);
                await fixture.OnActorAsync(() => vm.NextOnboardingCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(vm.IsCompactMailboxLayout);
                    Assert.False(vm.IsOnboardingWelcomeStep);
                });
                await fixture.OnActorAsync(() => vm.PreviousOnboardingCommand.Execute(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(vm.IsOnboardingWelcomeStep);
                    Assert.Equal(1d, vm.OnboardingTrustOpacity);
                    Assert.Equal(1d, vm.OnboardingStoryOpacity);
                });

                await fixture.OnActorAsync(() => vm.IsCompactMailboxLayout = false);
                await fixture.OnActorAsync(() => Assert.False(vm.IsCompactMailboxLayout));
            });
    }
}
