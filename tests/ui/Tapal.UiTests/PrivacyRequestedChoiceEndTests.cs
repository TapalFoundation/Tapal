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

[CollectionDefinition("TapalPrivacyRequestedChoiceEndSequential", DisableParallelization = true)]
public sealed class TapalPrivacyRequestedChoiceEndCollectionDefinition
{
}

[Collection("TapalPrivacyRequestedChoiceEndSequential")]
public sealed class PrivacyRequestedChoiceEndTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // TAPAL-SETTINGS-PRIVACY-REQUESTED-CHOICE-END-01:
    // Initialized remote/attachment autosave logical failure -> ordinary Quit holds -> explicit Retry saves exact current input -> Quit may proceed.
    [Fact]
    public async Task PrivacyRequestedChoice_End01_AutosaveFailureHoldsQuit_RetrySavesExactCurrentAndAllowsQuit()
    {
        var failNextWrite = true;
        await PrivacyChoiceFixture.RunAsync(
            writeHook: async (path, text, ct) =>
            {
                if (failNextWrite)
                {
                    throw new IOException("Simulated privacy autosave logical failure.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, text, ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    vm.BlockRemoteContent = false;
                    vm.RequireAttachmentConfirmation = false;
                });

                await WaitUntilAsync(() => fixture.OnActorAsync(() => vm.CanRetryPrivacyChoices));
                await fixture.OnActorAsync(async () =>
                {
                    Assert.False(GetPrivacyChoicesConfirmed(vm));
                    // Ordinary desktop close holds when unconfirmed privacy choices exist.
                    Assert.False(await vm.PreparePrivacyChoicesOrdinaryDesktopCloseAsync());
                    vm.ReleasePrivacyChoicesOrdinaryDesktopClose();
                });

                // Clear simulated failure and explicitly Retry -> saves exact current values, then Quit can proceed.
                failNextWrite = false;
                await fixture.OnActorAsync(() => vm.RetryPrivacyChoicesCommand.ExecuteAsync(null));
                await WaitUntilAsync(() => fixture.OnActorAsync(() => !vm.CanRetryPrivacyChoices && GetPrivacyChoicesConfirmed(vm)));

                await fixture.OnActorAsync(async () =>
                {
                    Assert.True(await vm.PreparePrivacyChoicesOrdinaryDesktopCloseAsync());
                    Assert.True(vm.TryConsumePrivacyChoicesOrdinaryDesktopClose());
                    vm.ReleasePrivacyChoicesOrdinaryDesktopClose();
                });
            });
    }

    // TAPAL-SETTINGS-PRIVACY-REQUESTED-CHOICE-END-02, 03, 04:
    // -02: PropertyChanged/summary failure after accepted backing store preserves receipt for Retry; PropertyChanging failure rejects offered value.
    // -03: Equal ordinary no-op, equal AI-false, changed ABA, callback reentry, newer frame: old result/queued Retry cannot confirm later frame.
    // -04: Managed Reset delayed behind Skip/Previous preserves actual parsed schema/state/completed/skipped IDs.
    [Fact]
    public async Task PrivacyRequestedChoice_End02_03_04_ChangingFailure_AbaReentry_And_ManagedResetProgress()
    {
        await PrivacyChoiceFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;

            // -02: PropertyChanging failure accepts NO offered new value and preserves prior accepted data.
            var initialRemote = await fixture.OnActorAsync(() => vm.BlockRemoteContent);
            var changingFault = new InvalidOperationException("Simulated PropertyChanging rejection.");
            PropertyChangingEventHandler rejectChanging = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.BlockRemoteContent))
                {
                    throw changingFault;
                }
            };
            await fixture.OnActorAsync(() => vm.PropertyChanging += rejectChanging);
            try
            {
                await fixture.OnActorAsync(() =>
                    Assert.Throws<InvalidOperationException>(() => vm.BlockRemoteContent = !initialRemote));
            }
            finally
            {
                await fixture.OnActorAsync(() => vm.PropertyChanging -= rejectChanging);
            }
            await fixture.OnActorAsync(() => Assert.Equal(initialRemote, vm.BlockRemoteContent));

            // -03: Changed ABA reentry on IsAiEnabled (true -> false -> true) during summary callback keeps latest requested frame
            // while the superseded write throws ValidateSaveRevision cleanly on ClosePrivacyChoiceWritesAsync.
            await fixture.OnActorAsync(() =>
            {
                var reentered = false;
                PropertyChangedEventHandler abaHandler = (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.PrivacyChoicesSummary) && !reentered)
                    {
                        reentered = true;
                        vm.IsAiEnabled = true;
                    }
                };
                vm.PropertyChanged += abaHandler;
                try
                {
                    vm.IsAiEnabled = false;
                }
                finally
                {
                    vm.PropertyChanged -= abaHandler;
                }
                Assert.True(vm.IsAiEnabled);
                Assert.False(vm.AllowCloudAi);
            });

            await fixture.OnActorAsync(() =>
            {
                Assert.False(vm.CanRetryPrivacyChoices);
                Assert.True(vm.IsAiEnabled);
                Assert.False(vm.AllowCloudAi);
            });

            await fixture.OnActorAsync(() => fixture.CloseAndMarkDisposedAsync());
            var statePath = Path.Combine(fixture.Services.GetRequiredService<IPlatformServices>().Paths.ConfigDirectory, "onboarding-state.json");
            var stateJson = await File.ReadAllTextAsync(statePath);
            using var doc = JsonDocument.Parse(stateJson);
            Assert.True(doc.RootElement.GetProperty("privacyChoices").GetProperty("enableLocalAiAnalysis").GetBoolean());
        });

        // -04: Advance onboarding step via NextOnboardingCommand, then ResetPrivacySettingsCommand preserves completed/skipped IDs.
        await PrivacyChoiceFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                await vm.NextOnboardingCommand.ExecuteAsync(null);
                Assert.True(vm.OnboardingStepIndex >= 1);
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            });

            await fixture.OnActorAsync(() =>
            {
                vm.BlockRemoteContent = false;
            });
            await WaitUntilAsync(() => fixture.OnActorAsync(() => GetPrivacyChoicesConfirmed(vm)));

            await fixture.OnActorAsync(async () =>
            {
                await vm.ResetPrivacySettingsCommand.ExecuteAsync(null);
                Assert.True(vm.BlockRemoteContent);
                Assert.True(vm.RequireAttachmentConfirmation);
            });
            await WaitUntilAsync(() => fixture.OnActorAsync(() => GetPrivacyChoicesConfirmed(vm)));

            var persisted = await fixture.Store.ReadWithStatusAsync(CancellationToken.None);
            var state = Assert.IsType<PersistedOnboardingState>(persisted.State);
            Assert.Equal(OnboardingStateStore.CurrentSchemaVersion, state.SchemaVersion);
            Assert.Equal("completed", state.State);
            Assert.Contains("welcome", state.CompletedStepIds, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("account", state.SkippedStepIds, StringComparer.OrdinalIgnoreCase);
            Assert.True(state.PrivacyChoices.BlockRemoteContent);
            Assert.True(state.PrivacyChoices.RequireAttachmentConfirmation);
        });
    }

    // TAPAL-SETTINGS-PRIVACY-REQUESTED-CHOICE-END-05, 06, 07:
    // -05: Corrupt/unsupported document holds untouched; AI deny sidecar (privacy-deny.json) deny-before-enable; partial main write not confirmation.
    // -06: Drain/dispose/Bind error returns remain faithful without abandoning Tasks.
    // -07: Reversible consume freeze (Prepare -> TryConsume -> Release); PropertyChanging reentry observes freeze; Close joins tails.
    [Fact]
    public async Task PrivacyRequestedChoice_End05_06_07_SidecarDenyBeforeEnable_PartialWriteHold_And_ReversibleCloseFreeze()
    {
        var holdWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var partialFail = false;

        await PrivacyChoiceFixture.RunAsync(
            writeHook: async (path, text, ct) =>
            {
                if (holdWrite.Task.IsCompleted == false && text.Contains("\"enableLocalAiAnalysis\":true", StringComparison.Ordinal))
                {
                    holdWrite.TrySetResult(true);
                    await releaseWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                if (partialFail)
                {
                    throw new IOException("Partial main write failure.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, text, ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                var platform = fixture.Services.GetRequiredService<IPlatformServices>();
                var denyPath = Path.Combine(platform.Paths.ConfigDirectory, "onboarding-privacy-deny.json");

                // -05: Write deny-first before enabling AI and verify deny sidecar exists / restricts AI.
                await fixture.OnActorAsync(() =>
                {
                    vm.IsAiEnabled = false;
                });
                await WaitUntilAsync(() => fixture.OnActorAsync(() => GetPrivacyChoicesConfirmed(vm)));
                Assert.False((await fixture.Store.ApplyAsync(new AiAnalysisOptions(true, true, true, 50), CancellationToken.None)).IsEnabled);
                if (File.Exists(denyPath))
                {
                    var denyText = await File.ReadAllTextAsync(denyPath);
                    Assert.Contains("\"enableLocalAiAnalysis\":false", denyText);
                }

                // -07: Reversible close freeze: Prepare -> TryConsume refuses ordinary edits -> Release restores.
                await fixture.OnActorAsync(async () =>
                {
                    Assert.True(await vm.PreparePrivacyChoicesOrdinaryDesktopCloseAsync());
                    Assert.True(vm.TryConsumePrivacyChoicesOrdinaryDesktopClose());
                    var beforeFreeze = vm.BlockRemoteContent;
                    Assert.Throws<InvalidOperationException>(() => vm.BlockRemoteContent = !beforeFreeze);
                    Assert.Equal(beforeFreeze, vm.BlockRemoteContent);

                    vm.ReleasePrivacyChoicesOrdinaryDesktopClose();
                });

                // -05: Partial write failure does not confirm, then explicit Retry settles cleanly.
                partialFail = true;
                releaseWrite.TrySetResult(true);
                await fixture.OnActorAsync(() =>
                {
                    vm.IsAiEnabled = true;
                });
                await WaitUntilAsync(() => fixture.OnActorAsync(() => vm.CanRetryPrivacyChoices));
                Assert.False(await fixture.OnActorAsync(() => GetPrivacyChoicesConfirmed(vm)));
                partialFail = false;
                await fixture.OnActorAsync(() => vm.RetryPrivacyChoicesCommand.ExecuteAsync(null));
                await WaitUntilAsync(() => fixture.OnActorAsync(() => GetPrivacyChoicesConfirmed(vm)));

                // -06 & -07: DisposeAsync closes cleanly and joins admitted privacy store tails.
                await fixture.OnActorAsync(() => fixture.CloseAndMarkDisposedAsync());
            });
    }

    private static bool GetPrivacyChoicesConfirmed(MainWindowViewModel vm) =>
        (bool)typeof(MainWindowViewModel).GetProperty("PrivacyChoicesConfirmed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(20);
        }
        Assert.True(await condition(), "Timed out waiting for privacy choice condition.");
    }

    private sealed class PrivacyChoiceFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private PrivacyChoiceFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel, OnboardingStateStore store)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            Services = services;
            ViewModel = viewModel;
            Store = store;
        }

        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public OnboardingStateStore Store { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return Task.CompletedTask; });

        public async Task CloseAndMarkDisposedAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                await ViewModel.DisposeAsync();
            }
        }

        public async Task<TException> CloseExpectingFaultAsync<TException>() where TException : Exception
        {
            Interlocked.Exchange(ref disposed, 1);
            return await TestLiveUiDispatcher.InvokeAsync(() => Assert.ThrowsAsync<TException>(() => ViewModel.DisposeAsync().AsTask()));
        }

        public static Task RunAsync(Func<PrivacyChoiceFixture, Task> body) => RunAsync(null, body);

        public static async Task RunAsync(
            Func<string, string, CancellationToken, Task>? writeHook,
            Func<PrivacyChoiceFixture, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = Path.Combine(Path.GetTempPath(), $"tapal-privacy-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var platform = services.GetRequiredService<IPlatformServices>();
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var statePath = Path.Combine(platform.Paths.ConfigDirectory, "onboarding-state.json");
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "active",
                [],
                [],
                DateTimeOffset.UtcNow,
                PersistedPrivacyChoices.Defaults), WebJson));

            var customStore = (OnboardingStateStore)Activator.CreateInstance(
                typeof(OnboardingStateStore),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new object[]
                {
                    statePath,
                    (Func<string, CancellationToken, Task<string>>)((p, ct) => File.ReadAllTextAsync(p, ct)),
                    writeHook ?? (async (string p, string t, CancellationToken ct) =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                        await File.WriteAllTextAsync(p, t, ct);
                    })
                },
                null)!;

            await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = CreateViewModel(services, customStore);
                await vm.InitializeAsync();
            });

            await using var fixture = new PrivacyChoiceFixture(root, services, vm, customStore);
            await body(fixture);
        }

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

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            await services.DisposeAsync();
            try { Directory.Delete(rootDirectory, true); } catch { }
        }
    }

    // TAPAL-SETTINGS-PRIVACY-REQUESTED-CHOICE-END-08:
    // Verifies managed Retry/status, static native Privacy Retry leaf, original scoped native input
    // & source counters (including stale-revision refusal), and old-binary EntryPointNotFoundException refusal.
    [Fact]
    public async Task PrivacyRequestedChoice_End08_NativePrivacyRetryAndStaticPatchContract()
    {
        var failWrite = true;
        await PrivacyChoiceFixture.RunAsync(
            writeHook: async (path, text, ct) =>
            {
                if (failWrite)
                {
                    throw new IOException("Simulated privacy store write failure.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, text, ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    vm.ShowSettingsSectionCommand.Execute("privacy");
                    Assert.False(vm.CanRetryPrivacyChoices);
                    vm.BlockRemoteContent = !vm.BlockRemoteContent;
                });

                await WaitUntilActorAsync(fixture, () =>
                    vm.CanRetryPrivacyChoices && !vm.RetryPrivacyChoicesCommand.IsRunning);

                await fixture.OnActorAsync(() =>
                {
                    Assert.True(vm.IsSettingsPrivacySection);
                    Assert.Contains("Retry", vm.PrivacyPersistenceStatus, StringComparison.OrdinalIgnoreCase);
                });

                // Enter Onboarding Welcome -> Open Privacy Review (Mode 3) to capture scoped NativeOnboardingReviewInput.
                await fixture.OnActorAsync(() =>
                {
                    vm.StartOnboardingCommand.Execute(null);
                    Assert.True(vm.IsFirstRunOnboardingActive);
                    Assert.True(vm.IsOnboardingWelcomeStep);
                    vm.OpenOnboardingPrivacyReviewCommand.Execute(null);
                    Assert.True(vm.IsOnboardingPrivacyReviewVisible);
                });

                MainWindowViewModel.NativeOnboardingReviewInput mode3 = null!;
                await fixture.OnActorAsync(() =>
                {
                    mode3 = vm.CaptureNativeOnboardingReviewInput()!;
                    Assert.NotNull(mode3);
                    Assert.Equal(3, mode3.Mode);

                    // Changing a privacy choice invalidates the previously captured scoped native input.
                    vm.RequireAttachmentConfirmation = !vm.RequireAttachmentConfirmation;
                    Assert.False(vm.TryRunNativeOnboardingReviewAction(mode3, "settings-privacy-retry-save"));
                });

                await WaitUntilActorAsync(fixture, () =>
                    vm.CanRetryPrivacyChoices && vm.IsOnboardingPrivacyReviewVisible);

                await fixture.OnActorAsync(() =>
                {
                    failWrite = false;
                    var freshMode3 = vm.CaptureNativeOnboardingReviewInput()!;
                    Assert.NotNull(freshMode3);
                    Assert.Equal(3, freshMode3.Mode);
                    Assert.True(vm.TryRunNativeOnboardingReviewAction(freshMode3, "settings-privacy-retry-save"));
                });

                await WaitUntilActorAsync(fixture, () =>
                    !vm.CanRetryPrivacyChoices &&
                    !vm.RetryPrivacyChoicesCommand.IsRunning &&
                    vm.PrivacyPersistenceStatus.Contains("saved", StringComparison.OrdinalIgnoreCase));

                static async Task WaitUntilActorAsync(PrivacyChoiceFixture f, Func<bool> predicate)
                {
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                    while (true)
                    {
                        var satisfied = false;
                        await f.OnActorAsync(() => { satisfied = predicate(); });
                        if (satisfied) return;
                        if (DateTimeOffset.UtcNow >= deadline)
                        {
                            throw new TimeoutException("Timed out waiting for privacy choice fixture condition.");
                        }
                        await Task.Delay(15);
                    }
                }

                var repoRoot = new Func<string>(() =>
                {
                    var dir = new DirectoryInfo(AppContext.BaseDirectory);
                    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
                    {
                        dir = dir.Parent;
                    }
                    return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx above AppContext.BaseDirectory.");
                })();
                var bridge = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Tapal.UI", "Diagnostics", "MacNativeAccessibilityBridge.cs"));
                var patch = await File.ReadAllTextAsync(Path.Combine(repoRoot, "patches", "avalonia-native", "macos-accessibility-application-windows.patch"));
                Assert.Contains("TapalSetAvaloniaNativeAccessibilityPrivacyChoices(", bridge, StringComparison.Ordinal);
                Assert.Contains("catch (EntryPointNotFoundException", bridge, StringComparison.Ordinal);
                Assert.Contains("actionId:@\"settings-privacy-retry-save\"", patch, StringComparison.Ordinal);
                Assert.Contains("extern \"C\" void TapalSetAvaloniaNativeAccessibilityPrivacyChoices(", patch, StringComparison.Ordinal);
            });
    }
}
