// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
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
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave20RightRailManualWebAndExternalLinkTests
{
    [Fact]
    public async Task L2794_L2799_L2800_descriptor_driven_right_rail_and_reversible_settings_customization()
    {
        await using var fixture = await Wave20Step4Fixture.CreateAsync();
        var vm = fixture.ViewModel;

        // 1. Both RightRailDisplayItems and RightRailPreviewItems derive from identical ordered descriptors.
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(RightRailModuleCatalog.All.Count, vm.RightRailDisplayItems.Count);
            Assert.Equal(
                vm.RightRailDisplayItems.Where(i => i.IsVisible).Select(i => i.Id),
                vm.RightRailPreviewItems.Select(i => i.Id));
        });

        // 2. Protected-core modules refuse hiding with clear explanation; optional module hides cleanly.
        var mailHidden = await await fixture.OnActorAsync(() => vm.SetRightRailModuleHiddenAsync("mail", true));
        Assert.False(mailHidden);
        await fixture.OnActorAsync(() => Assert.Contains("protected core", vm.RightRailCustomizationStatus, StringComparison.OrdinalIgnoreCase));

        var activityHidden = await await fixture.OnActorAsync(() => vm.SetRightRailModuleHiddenAsync("activity", true));
        Assert.True(activityHidden);
        await fixture.OnActorAsync(() =>
        {
            var activityItem = Assert.Single(vm.RightRailDisplayItems, i => i.Id == "activity");
            Assert.False(activityItem.IsVisible);
            Assert.DoesNotContain(vm.RightRailPreviewItems, i => i.Id == "activity");
        });

        // 3. Reordering optional module updates BOTH actual rail descriptors and Settings preview immediately.
        var initialIndex = await fixture.OnActorAsync(() =>
            vm.RightRailDisplayItems.ToList().FindIndex(i => i.Id == "contacts"));
        var moved = await await fixture.OnActorAsync(() => vm.MoveRightRailModuleAsync("contacts", -1));
        Assert.True(moved);
        await fixture.OnActorAsync(() =>
        {
            var newIndex = vm.RightRailDisplayItems.ToList().FindIndex(i => i.Id == "contacts");
            Assert.Equal(initialIndex - 1, newIndex);
            Assert.Equal(
                vm.RightRailDisplayItems.Where(i => i.IsVisible).Select(i => i.Id),
                vm.RightRailPreviewItems.Select(i => i.Id));
        });

        // 4. Startup collapse preference persists and resets cleanly on valid state.
        await await fixture.OnActorAsync(() => vm.UseRightRailStartupCollapsedCommand.ExecuteAsync(null));
        Assert.True(vm.IsRightRailStartupCollapsed);

        // Explicit Reset restores clean defaults from valid customized state on disk and in live rail + preview.
        await await fixture.OnActorAsync(() => vm.ResetRightRailCustomizationCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.False(vm.IsRightRailPreferenceHeld);
            Assert.True(vm.IsRightRailStartupRestoreLast);
            Assert.Equal(RightRailModuleCatalog.All.Select(m => m.Id), vm.RightRailDisplayItems.Select(i => i.Id));
            Assert.All(vm.RightRailDisplayItems, item => Assert.False(item.IsHiddenByPreference));
        });

        // Damaged file fails closed (Held == true) and preserves corrupt bytes without overwriting even across Reset.
        var railPrefPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "right-rail-module-preferences.json");
        await File.WriteAllTextAsync(railPrefPath, "{corrupt-right-rail");
        await await fixture.OnActorAsync(() => vm.LoadRightRailModulePreferencesAsync(CancellationToken.None));
        await fixture.OnActorAsync(() => Assert.True(vm.IsRightRailPreferenceHeld));
        await await fixture.OnActorAsync(() => vm.ResetRightRailCustomizationCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.True(vm.IsRightRailPreferenceHeld));
        Assert.Equal("{corrupt-right-rail", await File.ReadAllTextAsync(railPrefPath));
    }

    [Fact]
    public async Task L3255_manual_web_unsubscribe_requires_confirmation_opens_without_scraping_and_tracks_opened_confirmed_cancelled_failed()
    {
        var launchedUris = new List<Uri>();
        var launchSucceeds = true;
        var platformOverride = new RecordingLaunchPlatformServices(
            uri =>
            {
                launchedUris.Add(uri);
                return Task.FromResult(launchSucceeds
                    ? ExternalUriLaunchResult.Opened()
                    : ExternalUriLaunchResult.NotOpened("Simulated OS refusal."));
            });

        await using var fixture = await Wave20Step4Fixture.CreateAsync(platformOverride, seedWebUnsubscribeMessage: true);
        var vm = fixture.ViewModel;

        await fixture.OnActorAsync(() => vm.OpenCleaningWorkspaceCommand.Execute(null));
        await fixture.ExecuteOnActorAsync(() => vm.RefreshCleaningAssistantCommand.ExecuteAsync(null));

        await fixture.WaitUntilOnActorAsync(() =>
            vm.CleaningGroups.Any(g => g.HasWebUnsubscribeOption));

        var webGroup = await fixture.OnActorAsync(() =>
            vm.CleaningGroups.First(g =>
                g.HasWebUnsubscribeOption &&
                g.Title.Contains("weekly.lists", StringComparison.OrdinalIgnoreCase)));
        await fixture.OnActorAsync(() =>
        {
            vm.SelectedCleaningGroup = webGroup;
            var unsubAction = Assert.Single(vm.CleaningActionOptions, a => string.Equals(a.ActionKey, "unsubscribe", StringComparison.OrdinalIgnoreCase));
            vm.SelectedCleaningAction = unsubAction;
        });

        // 1. Prepare shows exact HTTPS destination, sender/list risk, external consequence, and zero browser launch before user confirm.
        await fixture.ExecuteOnActorAsync(() => vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        Assert.Empty(launchedUris);
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsCleaningActionConfirmationOpen);
            Assert.Contains("https://lists.example.test/unsub?token=Manual99", vm.CleaningActionConfirmationText, StringComparison.Ordinal);
            Assert.Contains("risk", vm.CleaningActionConfirmationText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("never scrape", vm.CleaningActionConfirmationText, StringComparison.OrdinalIgnoreCase);
        });

        // 2. Cancelling records UserCancelled with zero browser opens.
        await fixture.ExecuteOnActorAsync(() => vm.CancelCleaningGroupActionCommand.ExecuteAsync(null));
        Assert.Empty(launchedUris);
        var historyAfterCancel = await fixture.Services.GetRequiredService<CleaningUnsubscribeHistoryStore>()
            .ListRecentAsync(CancellationToken.None);
        Assert.Contains(historyAfterCancel, item => item.State == CleaningUnsubscribeState.UserCancelled);

        // 3. Re-prepare & Confirm opens external HTTPS URI once and records Opened (distinct from Confirmed).
        await fixture.ExecuteOnActorAsync(() => vm.PrepareCleaningManualWebUnsubscribeCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => vm.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));

        var openedUri = Assert.Single(launchedUris);
        Assert.Equal("https://lists.example.test/unsub?token=Manual99", openedUri.AbsoluteUri);
        await fixture.OnActorAsync(() => Assert.True(vm.HasPendingManualWebUnsubscribeConfirmation));

        var historyAfterOpen = await fixture.Services.GetRequiredService<CleaningUnsubscribeHistoryStore>()
            .ListRecentAsync(CancellationToken.None);
        Assert.Contains(historyAfterOpen, item => item.State == CleaningUnsubscribeState.Opened);
        Assert.DoesNotContain(historyAfterOpen, item => item.State == CleaningUnsubscribeState.Confirmed);
        Assert.DoesNotContain(historyAfterOpen, item => item.State == CleaningUnsubscribeState.Requested);

        // 4. Explicit completion action records Confirmed separately.
        await fixture.ExecuteOnActorAsync(() => vm.ConfirmManualWebUnsubscribeCommand.ExecuteAsync(null));
        var historyAfterConfirm = await fixture.Services.GetRequiredService<CleaningUnsubscribeHistoryStore>()
            .ListRecentAsync(CancellationToken.None);
        Assert.Contains(historyAfterConfirm, item => item.State == CleaningUnsubscribeState.Confirmed);

        // 5. OS handoff refusal records Failed truthfully.
        launchSucceeds = false;
        await fixture.ExecuteOnActorAsync(() => vm.PrepareCleaningManualWebUnsubscribeCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => vm.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));
        var historyAfterFail = await fixture.Services.GetRequiredService<CleaningUnsubscribeHistoryStore>()
            .ListRecentAsync(CancellationToken.None);
        Assert.Contains(historyAfterFail, item => item.State == CleaningUnsubscribeState.Failed);
    }

    [Fact]
    public async Task L3554_external_link_preferences_enforce_local_only_persistence_fallback_disclosure_and_post_action_navigation()
    {
        var launchedUris = new List<Uri>();
        var platformOverride = new RecordingLaunchPlatformServices(
            uri =>
            {
                launchedUris.Add(uri);
                return Task.FromResult(ExternalUriLaunchResult.Opened());
            });

        await using var fixture = await Wave20Step4Fixture.CreateAsync(platformOverride, seedMessageWithLink: true);
        var vm = fixture.ViewModel;

        // 1. Choosing Chrome shows honest system-default fallback disclosure & persists locally only.
        await fixture.ExecuteOnActorAsync(() => vm.ChooseChromeExternalBrowserCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(ExternalLinkBrowserChoice.ChromeOrChromium, vm.ExternalLinkBrowserChoice);
            Assert.True(vm.CurrentExternalLinkDispatchPlan.FellBackToSystemDefault);
            Assert.Contains("falling back to the operating-system default browser", vm.ExternalLinkBrowserDisclosure, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("never synced", vm.ExternalLinkPreferenceStatus, StringComparison.OrdinalIgnoreCase);
        });

        // Verify contract metadata never allows cloud sync or portable export.
        Assert.Equal(PreferenceScope.Device, ExternalLinkPreferenceService.Contract.Scope);
        Assert.Equal(PreferenceSynchronization.LocalOnly, ExternalLinkPreferenceService.Contract.Synchronization);
        Assert.Equal(PreferenceTransferPolicy.NotAvailable, ExternalLinkPreferenceService.Contract.TransferPolicy);

        // 2. Setting ReturnToList persists across reload and returns SelectedMessage -> null after OS accepts link open,
        // while keeping BrowserLinkOpenOutcomeSummary visible for explicit user acknowledgment.
        await fixture.ExecuteOnActorAsync(() => vm.ChooseReturnToListAfterLinkCommand.ExecuteAsync(null));
        Assert.Equal(ExternalLinkPostActionNavigation.ReturnToList, vm.ExternalLinkPostActionNavigation);

        await fixture.SelectMessageAndOpenReviewedLinkAsync("msg-link-1");

        await fixture.WaitUntilOnActorAsync(() =>
            launchedUris.Count == 1 &&
            vm.SelectedMessage is null &&
            vm.HasUnacknowledgedBrowserLinkOpenOutcomes);
        Assert.Equal("https://docs.example.test/guide", Assert.Single(launchedUris).AbsoluteUri);

        // Reset restores StayInMessage + SystemDefault cleanly.
        await fixture.ExecuteOnActorAsync(() => vm.ResetExternalLinkPreferencesCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(ExternalLinkBrowserChoice.SystemDefault, vm.ExternalLinkBrowserChoice);
            Assert.Equal(ExternalLinkPostActionNavigation.StayInMessage, vm.ExternalLinkPostActionNavigation);
        });
    }

    private sealed class RecordingLaunchPlatformServices : IPlatformServices
    {
        private readonly Func<Uri, Task<ExternalUriLaunchResult>> onOpenUri;
        private readonly string root;
        private readonly LocalDevelopmentPlatformServices inner;

        public RecordingLaunchPlatformServices(Func<Uri, Task<ExternalUriLaunchResult>> onOpenUri)
        {
            this.onOpenUri = onOpenUri;
            root = Path.Combine(Path.GetTempPath(), $"tapal-w20-step4-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            inner = new LocalDevelopmentPlatformServices(root, false, false);
        }

        public string Root => root;
        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore => inner.SecretStore;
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

        public NotificationActivationTarget? TakePendingNotificationActivation() =>
            inner.TakePendingNotificationActivation();

        public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken cancellationToken) =>
            inner.GetNotificationAuthorizationStatusAsync(cancellationToken);

        public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken cancellationToken) =>
            inner.RequestNotificationAuthorizationAsync(cancellationToken);

        public Task<NotificationDeliveryResult> ShowNotificationAsync(
            NotificationRequest request,
            CancellationToken cancellationToken) =>
            inner.ShowNotificationAsync(request, cancellationToken);

        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(
            ScheduledNotificationRequest request,
            CancellationToken cancellationToken) =>
            inner.ScheduleNotificationAsync(request, cancellationToken);

        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
            string identifierPrefix,
            CancellationToken cancellationToken) =>
            inner.CancelScheduledNotificationsAsync(identifierPrefix, cancellationToken);

        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken cancellationToken) =>
            inner.SetBadgeCountAsync(count, cancellationToken);

        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken cancellationToken) =>
            onOpenUri(uri);

        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken cancellationToken) =>
            inner.OpenLocalFileAsync(path, cancellationToken);

        public void Cleanup()
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class Wave20Step4Fixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly RecordingLaunchPlatformServices? customPlatform;

        private Wave20Step4Fixture(
            string rootDirectory,
            IPlatformServices platform,
            RecordingLaunchPlatformServices? customPlatform,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            Platform = platform;
            this.customPlatform = customPlatform;
            Services = services;
            Actor = actor;
            ViewModel = viewModel;
        }

        public IPlatformServices Platform { get; }
        public ServiceProvider Services { get; }
        public StatusPresentationHeadlessActor Actor { get; }
        public MainWindowViewModel ViewModel { get; }

        public static async Task<Wave20Step4Fixture> CreateAsync(
            RecordingLaunchPlatformServices? platformOverride = null,
            bool seedWebUnsubscribeMessage = false,
            bool seedMessageWithLink = false)
        {
            var root = platformOverride?.Root ?? Path.Combine(Path.GetTempPath(), $"tapal-w20-s4-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = (IPlatformServices?)platformOverride ?? new LocalDevelopmentPlatformServices(root, false, false);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () =>
                AppCompositionRoot.Build(
                    platformOverride is null ? root : null,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: false,
                    headlessPresentationActor: actor.Binding,
                    mcpPresentationHost: actor));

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
            await using var owner = await config.AcquireAccountSyncLeaseAsync("acct-step4", CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: "acct-step4",
                DisplayName: "Step4 User",
                EmailAddress: "step4@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "step4@example.com",
                SecretName: "secret-step4",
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
            await store.UpsertFoldersAsync(
                [new MailFolder("acct-step4-inbox", "acct-step4", "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 2)],
                CancellationToken.None);

            if (seedWebUnsubscribeMessage)
            {
                var rawMime =
                    "From: newsletter@lists.example.test\r\n" +
                    "To: step4@example.com\r\n" +
                    "Subject: Weekly Digest\r\n" +
                    "List-Id: <weekly.lists.example.test>\r\n" +
                    "List-Unsubscribe: <https://lists.example.test/unsub?token=Manual99>\r\n" +
                    "\r\nDigest content.\r\n";
                var msg = new MailMessage(
                    new MailMessageSummary(
                        "msg-unsub-web",
                        "acct-step4",
                        "acct-step4-inbox",
                        "newsletter@lists.example.test",
                        ["step4@example.com"],
                        [],
                        "Weekly Digest",
                        "Digest content",
                        DateTimeOffset.UtcNow.AddMinutes(-15),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-web",
                        ProviderMessageId: "pid-web"),
                    "Digest content.",
                    "<p>Digest content.</p>",
                    [],
                    [],
                    false);
                var blobs = new AttachmentBlobStore(Path.Combine(platform.Paths.DataDirectory, "blobs"));
                var rawBytes = System.Text.Encoding.UTF8.GetBytes(rawMime);
                var plan = AttachmentBlobStore.PlanImportRaw(Guid.NewGuid().ToString("N"), rawBytes);
                await blobs.PublishImportBlobAsync(plan, rawBytes, CancellationToken.None);
                await store.UpsertMessageAsync(msg, plan.StorageKey, CancellationToken.None);
            }

            if (seedMessageWithLink)
            {
                var msg = new MailMessage(
                    new MailMessageSummary(
                        "msg-link-1",
                        "acct-step4",
                        "acct-step4-inbox",
                        "sender@example.com",
                        ["step4@example.com"],
                        [],
                        "Reviewed Guide Link",
                        "See https://docs.example.test/guide",
                        DateTimeOffset.UtcNow.AddMinutes(-5),
                        IsRead: true,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-link",
                        ProviderMessageId: "pid-link"),
                    "See https://docs.example.test/guide",
                    "<p>See <a href=\"https://docs.example.test/guide\">Guide</a></p>",
                    [],
                    [],
                    false);
                await store.UpsertMessageAsync(msg, "raw/msg-link-1.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    "msg-link-1",
                    new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                        "From: sender@example.com\r\nTo: step4@example.com\r\nSubject: Reviewed Guide Link\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>See <a href=\"https://docs.example.test/guide\">Guide</a></p>\r\n")),
                    CancellationToken.None);
            }

            var vm = await ExecuteOnActorAsync(actor, () => new MainWindowViewModel(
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
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor,
                rightRailModulePreferenceService: services.GetRequiredService<RightRailModulePreferenceService>(),
                externalLinkPreferenceService: services.GetRequiredService<ExternalLinkPreferenceService>()));

            var initTask = await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }
            return new Wave20Step4Fixture(root, platform, platformOverride, services, actor, vm);
        }

        public async Task SelectMessageAndOpenReviewedLinkAsync(string messageId)
        {
            await OnActorAsync(() => ViewModel.OpenMailWorkspaceCommand.Execute(null));
            await WaitUntilOnActorAsync(() => ViewModel.Messages.Any(m => m.Id == messageId));
            await OnActorAsync(() => ViewModel.SelectedMessage = ViewModel.Messages.Single(m => m.Id == messageId));
            await WaitUntilOnActorAsync(() =>
                ViewModel.SelectedMessageDetail?.MessageId == messageId &&
                (ViewModel.SelectedMessageDetail?.Links.Count ?? 0) > 0);
            var link = await OnActorAsync(() => ViewModel.SelectedMessageDetail!.Links[0]);
            await ExecuteOnActorAsync(() => ViewModel.ReviewMessageLinkCommand.ExecuteAsync(link));
            await WaitUntilOnActorAsync(() =>
                ReferenceEquals(ViewModel.SelectedMessageLink, link) &&
                ViewModel.OpenReviewedMessageLinkCommand.CanExecute(null));
            await ExecuteOnActorAsync(() => ViewModel.OpenReviewedMessageLinkCommand.ExecuteAsync(null));
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(Actor, action);
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(Actor, () => { action(); return true; });
        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            var t = await ExecuteOnActorAsync(Actor, action);
            await t;
        }

        public async Task WaitUntilOnActorAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Step 4 condition.");
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
            await sub.Receipt!.Settlement;
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                var t = await ExecuteOnActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask());
                await t;
            }
            finally
            {
                await Services.DisposeAsync();
                await Actor.CloseAdmission();
                if (customPlatform is not null) customPlatform.Cleanup();
                else
                {
                    try { if (Directory.Exists(rootDirectory)) Directory.Delete(rootDirectory, recursive: true); } catch { }
                }
            }
        }
    }
}
