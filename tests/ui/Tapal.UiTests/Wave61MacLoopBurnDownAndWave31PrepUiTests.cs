// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave61Sequential", DisableParallelization = true)]
public sealed class TapalWave61CollectionDefinition;

[Collection("TapalWave61Sequential")]
public sealed class Wave61MacLoopBurnDownAndWave31PrepUiTests
{
    static Wave61MacLoopBurnDownAndWave31PrepUiTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task TapalSystemPresentationPreferencesPresenter_enables_Framework_Wave31_unchanged_source_deduplication()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w61-prefs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var inner = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            using var source = new FakeSystemPresentationPreferencesSource(
                new SystemPresentationPreferencesSnapshot(ReducedMotion: false, ReducedTransparency: false, HighContrast: false));
            var prefsPlatform = new TestPreferencesPlatformServices(inner, source);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                using var presenter = new TapalSystemPresentationPreferencesPresenter(prefsPlatform, prefsPlatform, source);
                var changedCount = 0;
                presenter.Changed += (_, _) => changedCount++;

                presenter.Start(_ => { });
                presenter.SetActive(true);
                Assert.True(presenter.Snapshot.IsObservationCurrent);
                Assert.True(presenter.Snapshot.IsActive);

                changedCount = 0;
                source.EmitUnchanged();
                Assert.Equal(0, changedCount);
                Assert.False(presenter.RefreshIfChanged());
                Assert.Equal(0, changedCount);

                source.Update(new SystemPresentationPreferencesSnapshot(
                    ReducedMotion: true, ReducedTransparency: false, HighContrast: false));
                Assert.True(changedCount >= 1);
                Assert.Equal(true, presenter.Snapshot.Preferences.ReducedMotion);
                return true;
            });
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ShellViewportLayoutCalculator_preserves_minimum_content_workspace_across_minimum_laptop_desktop_and_ultrawide_viewports()
    {
        Assert.Equal(ShellViewportClass.Minimum, ShellViewportLayoutCalculator.Classify(1180));
        Assert.Equal(ShellViewportClass.Laptop, ShellViewportLayoutCalculator.Classify(1366));
        Assert.Equal(ShellViewportClass.Desktop, ShellViewportLayoutCalculator.Classify(1440));
        Assert.Equal(ShellViewportClass.Ultrawide, ShellViewportLayoutCalculator.Classify(1800));
        Assert.Equal(ShellViewportClass.Ultrawide, ShellViewportLayoutCalculator.Classify(2560));

        var maxedSaved = new ShellLayoutPreferences(
            ShellLayoutPreferenceService.CurrentSchemaVersion,
            IsAccountRailVisible: true,
            IsConversationListVisible: true,
            IsContentWorkspaceVisible: true,
            IsContextRailVisible: true,
            IsStatusBarVisible: true,
            AccountRailWidth: ShellLayoutPreferenceService.AccountRailMaximumWidth,
            ConversationListWidth: ShellLayoutPreferenceService.ConversationListMaximumWidth,
            ContextRailWidth: ShellLayoutPreferenceService.ContextRailMaximumWidth);

        var minResolution = ShellViewportLayoutCalculator.Resolve(1180, maxedSaved);
        Assert.Equal(ShellViewportClass.Minimum, minResolution.ViewportClass);
        Assert.True(minResolution.ClampedFromSavedPreferences);
        Assert.True(minResolution.AutoCompactedContextRail);
        Assert.True(minResolution.ReservedContentWidth >= ShellViewportLayoutCalculator.MinimumContentWorkspaceWidth);

        // Saved preferences object must remain unmutated.
        Assert.Equal(ShellLayoutPreferenceService.AccountRailMaximumWidth, maxedSaved.AccountRailWidth);
        Assert.Equal(ShellLayoutPreferenceService.ConversationListMaximumWidth, maxedSaved.ConversationListWidth);
        Assert.Equal(ShellLayoutPreferenceService.ContextRailMaximumWidth, maxedSaved.ContextRailWidth);

        var laptopResolution = ShellViewportLayoutCalculator.Resolve(1366, maxedSaved);
        Assert.Equal(ShellViewportClass.Laptop, laptopResolution.ViewportClass);
        Assert.True(laptopResolution.ReservedContentWidth >= ShellViewportLayoutCalculator.MinimumContentWorkspaceWidth);

        var ultrawideResolution = ShellViewportLayoutCalculator.Resolve(1800, maxedSaved);
        Assert.Equal(ShellViewportClass.Ultrawide, ultrawideResolution.ViewportClass);
        Assert.False(ultrawideResolution.ClampedFromSavedPreferences);
        Assert.Equal(maxedSaved.ContextRailWidth, ultrawideResolution.ContextRailWidth);
    }

    [Fact]
    public async Task MainWindowViewModel_historical_stop_receipt_command_surfaces_cross_restart_receipts_and_resets_on_account_switch()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w61-stop-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        ServiceProvider? services1 = null;
        MainWindowViewModel? vm1 = null;
        ServiceProvider? services2 = null;
        MainWindowViewModel? vm2 = null;

        try
        {
            const string acctA = "acct-w61-a";
            const string acctB = "acct-w61-b";
            ProviderContentFetchTicket ticket;

            services1 = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store1 = services1.GetRequiredService<ILocalMailStore>();
            await store1.InitializeAsync(CancellationToken.None);
            var config1 = services1.GetRequiredService<AccountConfigurationStore>();

            foreach (var acctId in new[] { acctA, acctB })
            {
                await using var lease = await config1.AcquireAccountSyncLeaseAsync(acctId, CancellationToken.None);
                var identity = new MailIdentity($"{acctId}:primary", acctId, $"{acctId}@example.test", acctId, null);
                var draft = new StoredImapSmtpAccount(
                    acctId, acctId, $"{acctId}@example.test", "custom-imap-smtp",
                    "imap.example.test", 993, MailTransportSecurity.SslTls,
                    "smtp.example.test", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.BasicPassword, $"{acctId}@example.test", $"{acctId}-secret-w61", 100, true)
                {
                    Identities = [identity],
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var prov = await config1.BeginImapProvisioningAsync(draft, lease, CancellationToken.None);
                await config1.SaveAsync(prov.Account, CancellationToken.None, lease);
                await store1.UpsertAccountAsync(
                    new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = prov.Account.AccountIncarnationId
                    },
                    CancellationToken.None);
                await store1.UpsertFoldersAsync(
                    [new MailFolder($"{acctId}-inbox", acctId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                    CancellationToken.None);
            }

            var msg = new MailMessage(
                new MailMessageSummary(
                    "msg-w61-stop-1", acctA, $"{acctA}-inbox", "sender@example.test", [$"{acctA}@example.test"], [],
                    "Stop History Item", "Body", DateTimeOffset.UtcNow, false, false, false, "t-w61", "901"),
                "Body", "<p>Body</p>", [], [], false);
            var loc = new RemoteMessageLocation("INBOX", "901", 1);
            await ((IProviderMessageIdentityStore)store1).UpsertProviderMessageAsync(msg, loc, null, CancellationToken.None);
            var fetch = await ((IProviderContentFetchStore)store1).BeginProviderContentFetchAsync(
                new ProviderContentFetchRequest(acctA, msg.Summary.Id, $"{acctA}-inbox", ProviderContentFetchRoute.Imap, "901", loc),
                CancellationToken.None);
            ticket = Assert.IsType<ProviderContentFetchTicket>(fetch.Ticket);

            await services1.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            vm1 = await TestLiveUiDispatcher.InvokeAsync(() => services1.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm1.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm1.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm1.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() => { vm1.OpenMailWorkspaceCommand.Execute(null); return true; });
            await WaitUntilAsync(vm1, () => vm1.MailLoading.IsReady && vm1.Accounts.Any(a => a.Id == acctA));
            await TestLiveUiDispatcher.InvokeAsync(() => { vm1.SelectedAccount = Assert.Single(vm1.Accounts, a => a.Id == acctA); return true; });
            await WaitUntilAsync(vm1, () => vm1.SelectedAccount?.Id == acctA && vm1.CanReviewProviderContentRecovery);
            await TestLiveUiDispatcher.InvokeAsync(() => vm1.ReviewProviderContentRecoveryCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm1, () => vm1.IsProviderContentRecoveryConfirmationOpen && vm1.CanStopReviewedProviderContentAttempts);
            await TestLiveUiDispatcher.InvokeAsync(() => vm1.StopReviewedProviderContentAttemptsCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm1, () => !vm1.IsProviderContentRecoveryBusy && vm1.LastStopUsedDurableJournal);

            await TestLiveUiDispatcher.InvokeAsync(() => vm1.DisposeAsync().AsTask());
            vm1 = null;
            await services1.DisposeAsync();
            services1 = null;
            SqliteConnection.ClearAllPools();

            // Fresh instance simulates cross-restart readback.
            services2 = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            vm2 = await TestLiveUiDispatcher.InvokeAsync(() => services2.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm2.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm2.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm2.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() => { vm2.OpenMailWorkspaceCommand.Execute(null); return true; });
            await WaitUntilAsync(vm2, () => vm2.MailLoading.IsReady && vm2.Accounts.Any(a => a.Id == acctA) && vm2.Accounts.Any(a => a.Id == acctB));

            await TestLiveUiDispatcher.InvokeAsync(() => { vm2.SelectedAccount = Assert.Single(vm2.Accounts, a => a.Id == acctA); return true; });
            await WaitUntilAsync(vm2, () => vm2.SelectedAccount?.Id == acctA && vm2.CanRefreshHistoricalStopReceipts);

            await TestLiveUiDispatcher.InvokeAsync(() => vm2.RefreshHistoricalStopReceiptsForSelectedAccountCommand.ExecuteAsync(null));
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.True(vm2.HasHistoricalStopReceipts);
                Assert.NotEmpty(vm2.HistoricalStopReceipts);
                Assert.DoesNotContain(ticket.Token, vm2.HistoricalStopReceiptSummary, StringComparison.Ordinal);
                foreach (var projection in vm2.HistoricalStopReceipts)
                {
                    Assert.False(projection.ExposesRawTokens);
                    Assert.False(projection.GrantsRetryCapability);
                    Assert.DoesNotContain(ticket.Token, projection.Summary, StringComparison.Ordinal);
                }
                return true;
            });

            // Switching to account B must clear account A's historical stop receipt presentation.
            await TestLiveUiDispatcher.InvokeAsync(() => { vm2.SelectedAccount = Assert.Single(vm2.Accounts, a => a.Id == acctB); return true; });
            await WaitUntilAsync(vm2, () => vm2.SelectedAccount?.Id == acctB && !vm2.HasHistoricalStopReceipts);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Equal("No historical download stop receipts inspected.", vm2.HistoricalStopReceiptSummary);
                return true;
            });
        }
        finally
        {
            if (vm1 is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm1.DisposeAsync().AsTask());
            if (services1 is not null) await services1.DisposeAsync();
            if (vm2 is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm2.DisposeAsync().AsTask());
            if (services2 is not null) await services2.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_exposes_rules_reconciliation_calendar_free_busy_and_wave31_wiring()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var repoRoot = RepositoryRoot();
        var mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        Assert.Contains("HistoricalStopReceiptSummary", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("HistoricalStopReceipts", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("HasHistoricalStopReceipts", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("RefreshHistoricalStopReceiptsForSelectedAccountCommand", mainWindowXaml, StringComparison.Ordinal);

        var programCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Tapal.Platform.Desktop", "Program.cs"));
        Assert.Contains("InnvtDesktopBootstrap.Build<TapalApplication>", programCs, StringComparison.Ordinal);

        var root = Path.Combine(Path.GetTempPath(), $"tapal-w61-cal-rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var tomorrowStart = DateTimeOffset.UtcNow.AddHours(2);
            await store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent(
                        "cal-work-1", null, "Work Sync", tomorrowStart, tomorrowStart.AddHours(1),
                        null, null, [], AvailabilityStatus: "Busy", SourceAccountId: "acct-work"),
                    new CalendarEvent(
                        "cal-personal-1", null, "Doctor Visit", tomorrowStart.AddMinutes(30), tomorrowStart.AddHours(2),
                        null, null, [], AvailabilityStatus: "Busy", SourceAccountId: "acct-personal")
                ],
                CancellationToken.None);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Equal(0, vm.UnconfirmedOriginalMailRulesCount);
                Assert.False(vm.HasUnconfirmedOriginalMailRules);
                Assert.Equal("No saved original Mail Rules outcomes loaded.", vm.OriginalMailRulesReconciliationSummary);
                Assert.Equal(ShellViewportClass.Laptop, vm.ResolveResponsiveShellLayout(1366).ViewportClass);
                Assert.Equal(ShellViewportClass.Ultrawide, vm.ResolveResponsiveShellLayout(1800).ViewportClass);
                vm.OpenCalendarCompanionCommand.Execute(null);
                return true;
            });

            await WaitUntilAsync(vm, () => !vm.IsCalendarLoadingState && vm.CalendarEvents.Count >= 2);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Contains("cross-account overlap", vm.CalendarCrossAccountFreeBusySummary, StringComparison.OrdinalIgnoreCase);
                return true;
            });
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    private sealed class FakeSystemPresentationPreferencesSource(SystemPresentationPreferencesSnapshot initial)
        : ISystemPresentationPreferencesSource
    {
        private SystemPresentationPreferencesSnapshot snapshot = initial;

        public SystemPresentationPreferencesSnapshot Snapshot => snapshot;
        public event EventHandler? Changed;

        public void Refresh() { }
        public void EmitUnchanged() => Changed?.Invoke(this, EventArgs.Empty);
        public void Update(SystemPresentationPreferencesSnapshot next)
        {
            snapshot = next;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() { }
    }

    private sealed class TestPreferencesPlatformServices(
        LocalDevelopmentPlatformServices inner,
        ISystemPresentationPreferencesSource source)
        : IPlatformServices, IPlatformPresentationPreferences
    {
        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore => inner.SecretStore;
        public bool PrefersReducedMotion => inner.PrefersReducedMotion;
        public bool PrefersDarkTheme => inner.PrefersDarkTheme;
        public bool IsNetworkAvailable => inner.IsNetworkAvailable;
        public ISystemPresentationPreferencesSource? PresentationPreferencesSource => source;
        public event EventHandler? PresentationPreferencesRefreshRequested { add { } remove { } }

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
        public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest r, CancellationToken ct) => inner.ShowNotificationAsync(r, ct);
        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest r, CancellationToken ct) => inner.ScheduleNotificationAsync(r, ct);
        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string p, CancellationToken ct) => inner.CancelScheduledNotificationsAsync(p, ct);
        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) => inner.SetBadgeCountAsync(count, ct);
        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) => inner.OpenExternalUriAsync(uri, ct);
        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) => inner.OpenLocalFileAsync(path, ct);
    }

    private static async Task WaitUntilAsync(MainWindowViewModel vm, Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(condition)) return;
            await Task.Delay(25);
        }

        Assert.True(await TestLiveUiDispatcher.InvokeAsync(condition), "Timed out waiting for Wave61 UI condition.");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Tapal repository root.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
