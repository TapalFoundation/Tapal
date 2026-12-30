// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.ComponentModel;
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
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave20CalendarAndCleaningUiTests
{
    [Fact]
    public async Task L1148_cleaning_ui_keeps_unconfirmed_batch_visible_warning_and_non_actionable_without_queue_id()
    {
        await using var fixture = await CalendarCleaningUiFixture.CreateAsync();
        var vm = fixture.ViewModel;
        var store = fixture.Services.GetRequiredService<CleaningOperationBatchStore>();
        var now = new DateTimeOffset(2026, 12, 17, 11, 0, 0, TimeSpan.Zero);
        var batchId = Guid.NewGuid().ToString("N");

        var batch = new CleaningOperationBatchRecord(
            batchId,
            now,
            now.AddSeconds(2),
            "sender:unconfirmed@example.com",
            "Unconfirmed Sender",
            "archive",
            "Archive",
            CleaningOperationBatchState.Partial,
            RequestedCount: 2,
            CompletedCount: 1,
            SkippedCount: 0,
            FailedCount: 0,
            Items:
            [
                new CleaningOperationBatchItem(
                    "msg-unc-ui-1",
                    "acct-cal-clean",
                    "Archive",
                    CleaningOperationItemState.EffectUnconfirmed,
                    "Effect unconfirmed without exact queue operation ID.",
                    QueueOperationId: null),
                new CleaningOperationBatchItem(
                    "msg-ok-ui-2",
                    "acct-cal-clean",
                    "Archive",
                    CleaningOperationItemState.CompletedLocalOnly,
                    "Completed locally.",
                    QueueOperationId: null)
            ])
        {
            UnconfirmedCount = 1
        };

        await store.SaveAsync(batch, CancellationToken.None);
        await fixture.ExecuteOnActorAsync(() => vm.RefreshCleaningAssistantCommand.ExecuteAsync(null));

        await fixture.OnActorAsync(() =>
        {
            var card = Assert.Single(vm.CleaningOperationBatches, b => b.Id == batchId);
            Assert.True(card.IsWarning);
            Assert.Contains("unconfirmed", card.CountLabel + " " + card.ReplayLabel + " " + card.RecoveryLabel, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("1 effect(s) unconfirmed", vm.CleaningOperationBatchSummary, StringComparison.OrdinalIgnoreCase);
            // Ambiguous effect without exact queue ID must never enable Pause / Resume / Cancel replay controls.
            Assert.False(vm.IsCleaningReplayCancellationAvailable);
            Assert.False(vm.IsCleaningReplayPauseAvailable);
            Assert.False(vm.IsCleaningReplayResumeAvailable);
        });
    }

    [Fact]
    public async Task L1948_and_L1950_rsvp_reply_export_and_draft_preflight_preserve_atomic_truth_and_throwing_observers()
    {
        await using var fixture = await CalendarCleaningUiFixture.CreateAsync(seedEvent: true);
        var vm = fixture.ViewModel;

        // 1. Throwing PropertyChanged observer during RSVP export preflight failure must be contained
        // and must NOT leave partial export files or zero sends.
        var preflightObserverCalls = 0;
        void PreflightThrowingObserver(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(MainWindowViewModel.CalendarRsvpStatus) or nameof(MainWindowViewModel.StatusText))
            {
                preflightObserverCalls++;
                if (e.PropertyName == nameof(MainWindowViewModel.CalendarRsvpStatus))
                    throw new InvalidOperationException("Simulated preflight UI observer fault.");
            }
        }

        await fixture.OnActorAsync(() =>
        {
            vm.CalendarRsvpAttendeeEmail = string.Empty;
            vm.PropertyChanged += PreflightThrowingObserver;
        });
        try
        {
            await fixture.ExecuteOnActorAsync(() => vm.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(preflightObserverCalls > 0);
                Assert.Contains("attendee", vm.CalendarRsvpStatus, StringComparison.OrdinalIgnoreCase);
            });

            // Draft preflight failure with unmatched attendee sender holds truthfully and contains faults.
            await fixture.OnActorAsync(() => vm.CalendarRsvpAttendeeEmail = "stranger@unmatched.example");
            await fixture.ExecuteOnActorAsync(() => vm.PrepareSelectedCalendarAcceptReplyDraftCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Contains("sender identity", vm.CalendarRsvpStatus + " " + vm.StatusText, StringComparison.OrdinalIgnoreCase);
            });
        }
        finally
        {
            await fixture.OnActorAsync(() => vm.PropertyChanged -= PreflightThrowingObserver);
        }
        Assert.Empty(fixture.GetExportedRsvpFiles());

        // 2. Valid RSVP file export writes collision-safe owner-only .ics, contains throwing audit observer,
        // and preserves a newer status headline published during audit without overwriting it.
        var sawAuditAdd = false;
        void AuditThrowingObserver(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            sawAuditAdd = true;
            vm.CalendarRsvpStatus = "Newer status set during audit observer";
            throw new InvalidOperationException("Simulated audit observer fault after export.");
        }

        await fixture.OnActorAsync(() =>
        {
            vm.CalendarRsvpAttendeeEmail = "user@example.com";
            vm.AuditLog.CollectionChanged += AuditThrowingObserver;
        });
        try
        {
            await fixture.ExecuteOnActorAsync(() => vm.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
        }
        finally
        {
            await fixture.OnActorAsync(() => vm.AuditLog.CollectionChanged -= AuditThrowingObserver);
        }

        var exported = Assert.Single(fixture.GetExportedRsvpFiles());
        var ics = await File.ReadAllTextAsync(exported);
        Assert.Contains("METHOD:REPLY", ics, StringComparison.Ordinal);
        Assert.Contains("PARTSTAT=ACCEPTED", ics, StringComparison.Ordinal);
        Assert.Contains("user@example.com", ics, StringComparison.OrdinalIgnoreCase);
        Assert.True(sawAuditAdd);

        await fixture.OnActorAsync(() =>
        {
            // Newer audit-published notice is preserved rather than overwritten by the completed export status.
            Assert.Equal("Newer status set during audit observer", vm.CalendarRsvpStatus);
            // Export path never leaks local directory root in public status.
            Assert.DoesNotContain(fixture.DataDirectory, vm.CalendarRsvpStatus, StringComparison.OrdinalIgnoreCase);
        });

        // Second export creates a distinct collision-safe file (-reply-2.ics) without overwriting existing file.
        await fixture.ExecuteOnActorAsync(() => vm.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
        Assert.Equal(2, fixture.GetExportedRsvpFiles().Length);

        // Zero automatic send or remote sync ever occurred.
        var ops = await fixture.Store.ListQueuedOperationsAsync(50, CancellationToken.None);
        Assert.Empty(ops);
    }

    private sealed class CalendarCleaningUiFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;

        private CalendarCleaningUiFixture(
            string rootDirectory,
            string dataDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            ILocalMailStore store)
        {
            this.rootDirectory = rootDirectory;
            DataDirectory = dataDirectory;
            Services = services;
            ViewModel = viewModel;
            Store = store;
        }

        public string DataDirectory { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public string RsvpExportDirectory => Path.Combine(DataDirectory, "exports", "calendar-rsvp");

        public string[] GetExportedRsvpFiles() =>
            Directory.Exists(RsvpExportDirectory)
                ? Directory.GetFiles(RsvpExportDirectory, "*.ics", SearchOption.TopDirectoryOnly)
                : [];

        public static async Task<CalendarCleaningUiFixture> CreateAsync(bool seedEvent = false)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w20-calclean-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            TestLiveUiDispatcher.EnsureInitialized();
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: true));

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync("acct-cal-clean", CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: "acct-cal-clean",
                DisplayName: "Calendar User",
                EmailAddress: "user@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "user@example.com",
                SecretName: "secret-cal-clean",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            await config.SaveAsync(prov.Account, CancellationToken.None, owner);
            await store.UpsertAccountAsync(
                new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = prov.Account.AccountIncarnationId
                },
                CancellationToken.None);

            var today = DateTimeOffset.UtcNow;
            var baseStart = new DateTimeOffset(today.Year, today.Month, today.Day, 15, 30, 0, TimeSpan.Zero);
            var ev = new CalendarEvent(
                "evt-w20-rsvp",
                "uid-w20-rsvp@example.com",
                "Architecture Signoff",
                baseStart,
                baseStart.AddHours(1),
                "Conference Room",
                "organizer@example.com",
                ["user@example.com"]);
            if (seedEvent)
            {
                await store.UpsertCalendarEventsAsync([ev], CancellationToken.None);
            }

            var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
            var vm = await TestLiveUiDispatcher.InvokeAsync(() => new MainWindowViewModel(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                services.GetRequiredService<IMailCommandService>(),
                store,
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
                config,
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
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actorBinding));

            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                {
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            var fixture = new CalendarCleaningUiFixture(root, platform.Paths.DataDirectory, services, vm, store);
            if (seedEvent)
            {
                await fixture.OnActorAsync(() => vm.OpenCalendarCompanionCommand.Execute(null));
                await fixture.WaitUntilOnActorAsync(() => vm.IsCalendarWorkspaceVisible && !vm.IsCalendarLoadingState && vm.CalendarEvents.Any(c => c.Id == ev.Id));
                await fixture.OnActorAsync(() =>
                {
                    vm.SelectedCalendarEvent = vm.CalendarEvents.Single(c => c.Id == ev.Id);
                });
            }
            return fixture;
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });
        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            Task? running = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                running = action();
                return true;
            });
            await running!;
        }

        private async Task WaitUntilOnActorAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Calendar/Cleaning UI condition.");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await Services.DisposeAsync();
                try { if (Directory.Exists(rootDirectory)) Directory.Delete(rootDirectory, recursive: true); }
                catch { }
            }
        }
    }
}
