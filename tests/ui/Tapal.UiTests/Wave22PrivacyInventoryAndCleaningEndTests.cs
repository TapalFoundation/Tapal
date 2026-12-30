// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.Calendar.Core;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Localization;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave22PrivacyInventoryAndCleaningEndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_Wave12E_services_and_section_12_5_pre_export_disclosure()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w22-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        var stubFactory = new StubDiagnosticRootFactory();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor,
                existingDiagnosticRootFactory: stubFactory));

            var updateService = services.GetRequiredService<TapalUpdateManifestEvaluationService>();
            var multiDevice = services.GetRequiredService<TapalMultiDeviceSurfaceCoordinator>();
            var inventoryService = services.GetRequiredService<TapalDataAndAccessInventoryService>();
            var bundleService = services.GetRequiredService<DiagnosticsBundleService>();

            Assert.True(bundleService.HasExistingDiagnosticRootFactory);
            var req1 = DiagnosticReadRequest.Create("a.log", 1024);
            var req2 = DiagnosticReadRequest.Create("b.log", 1024);
            bundleService.PrepareExistingDiagnosticLogsRoot(req1, req2, new ImmediateReadOperation());
            Assert.Equal(1, stubFactory.PrepareCount);

            // Verify update manifest evaluation via Tapal service.
            var bin = "tapal-release-bin"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bin)).ToLowerInvariant();
            var validSig = Convert.ToBase64String("sig"u8.ToArray());
            var json = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion": 1,
              "appId": "tapal",
              "version": "2.0.0",
              "channel": "stable",
              "publishedAtUtc": "2026-12-18T06:30:00Z",
              "manifestSignatureBase64": "{{validSig}}",
              "signingKeyId": "tapal-k1",
              "artifacts": [{"runtimeIdentifier":"osx-arm64","fileName":"Tapal-2.0.0.tar.gz","sizeBytes":{{bin.Length}},"sha256":"{{hash}}"}]
            }
            """);
            var eval = updateService.Evaluate(
                new AppSemanticVersion(1, 0, 0),
                json,
                bin,
                hasLocalArtifactBytes: true,
                manifestSignatureVerifier: (_, s, k) => s == validSig && k == "tapal-k1");
            Assert.True(eval.IsApprovedForStaging);

            // Verify C1480 multi-device coordinator resolves desktop navigation + continuity offer.
            var navPlan = multiDevice.ResolveWorkspaceNavigation(
                TapalWave12CFrameworkAdapters.CaptureWorkspaceRegionSnapshot(1440, 900, 1, []),
                1.0,
                new AdaptivePreservedInteractionState(SelectionId: "msg-1"));
            Assert.Equal("msg-1", navPlan.PreservedState.SelectionId);

            // Verify §12.5 pre-export disclosure covers every required exclusion.
            var disclosure = await bundleService.CapturePreExportDisclosureAsync(CancellationToken.None);
            Assert.Contains(disclosure.ExcludedInformation, x => x.Contains("bodies and subjects", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(disclosure.ExcludedInformation, x => x.Contains("MIME", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(disclosure.ExcludedInformation, x => x.Contains("credentials, tokens, and app passwords", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(disclosure.ExcludedInformation, x => x.Contains("Personal local filesystem paths", StringComparison.OrdinalIgnoreCase));

            var snapshot = await inventoryService.CaptureAsync(
                new DataAndAccessInventoryContext(
                    BlockRemoteContent: true,
                    RequireAttachmentConfirmation: true,
                    IsLocalAiEnabled: false,
                    IsLocalEmbeddingsEnabled: false,
                    AllowCloudAi: false,
                    HasLegacyModelMetadata: false,
                    NotificationModeSummary: "Direct device",
                    PendingScheduledSendCount: 0,
                    HelperAuditEventCount: 0,
                    ImportRunCount: 0,
                    CrashDiagnosticCount: 0),
                CancellationToken.None);
            Assert.False(snapshot.OptionalDiagnosticsEnabledByDefault);
            Assert.False(snapshot.OptionalDiagnosticsRequiredForNormalUse);
            Assert.Equal(9, snapshot.Entries.Count);
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task Privacy_DataAndAccessInventory_populates_all_section_12_4_categories_filters_live_and_redacts_support_export()
    {
        await using var fixture = await Wave22UiFixture.CreateAsync(seedMailAndCalendar: true);
        var vm = fixture.ViewModel;

        await fixture.OnActorAsync(() => vm.ShowSettingsSectionCommand.Execute("privacy"));
        await fixture.WaitUntilOnActorAsync(() => vm.FilteredPrivacyDataAccessInventory.Count == 9);

        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsSettingsPrivacySection);
            Assert.Equal(9, vm.PrivacyDataAccessInventory.Count);
            Assert.Equal(9, vm.FilteredPrivacyDataAccessInventory.Count);
            Assert.Contains("Optional diagnostics off by default", vm.PrivacyInventorySummary, StringComparison.OrdinalIgnoreCase);

            var categories = vm.PrivacyDataAccessInventory.Select(e => e.Category).ToArray();
            Assert.Contains("Provider OAuth Grants & App Passwords", categories);
            Assert.Contains("OS Permissions", categories);
            Assert.Contains("Notification Mode & Provider Dependency", categories);
            Assert.Contains("Scheduled-Send Ownership", categories);
            Assert.Contains("Imports & Device Transfers", categories);
            Assert.Contains("Private Server Processors & Data Retention", categories);
            Assert.Contains("OS Model Capability & Legacy Metadata", categories);
            Assert.Contains("Helpers & External Integrations", categories);
            Assert.Contains("Support & Diagnostics Exports", categories);

            // Zero leaked personal paths, credentials, or mail subjects/bodies inside inventory text.
            foreach (var entry in vm.PrivacyDataAccessInventory)
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.Purpose));
                Assert.False(string.IsNullOrWhiteSpace(entry.ScopeAndLocation));
                Assert.False(string.IsNullOrWhiteSpace(entry.LastUseSummary));
                Assert.False(string.IsNullOrWhiteSpace(entry.RevokeOrDisableConsequence));
                Assert.False(string.IsNullOrWhiteSpace(entry.DeleteLocalDataConsequence));
                Assert.False(string.IsNullOrWhiteSpace(entry.ReEnablePath));
                Assert.DoesNotContain(fixture.Root, entry.ScopeAndLocation, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Architecture Signoff", entry.CurrentStatus, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("newsletter@weekly-brief.example.com", entry.CurrentStatus, StringComparison.OrdinalIgnoreCase);
            }

            // §12.5 pre-export disclosure summary check.
            Assert.Contains("Message bodies and subjects", vm.DiagnosticsPreExportExcludedSummary, StringComparison.Ordinal);
            Assert.Contains("OAuth credentials, tokens, and app passwords", vm.DiagnosticsPreExportExcludedSummary, StringComparison.Ordinal);
            Assert.Contains("Personal local filesystem paths", vm.DiagnosticsPreExportExcludedSummary, StringComparison.Ordinal);

            // Live search filter + clear.
            vm.PrivacyInventorySearchQuery = "Scheduled";
            Assert.Single(vm.FilteredPrivacyDataAccessInventory);
            Assert.Equal("scheduled-send-ownership", vm.FilteredPrivacyDataAccessInventory[0].Id);

            vm.PrivacyInventorySearchQuery = "Support";
            Assert.Equal(2, vm.FilteredPrivacyDataAccessInventory.Count);

            vm.PrivacyInventorySearchQuery = "Diagnostics Exports";
            var supportEntry = Assert.Single(vm.FilteredPrivacyDataAccessInventory);
            Assert.Equal("support-diagnostics-exports", supportEntry.Id);
            Assert.True(supportEntry.IsOptionalDiagnostic);
            Assert.False(supportEntry.IsEnabledByDefault);

            vm.ClearPrivacyInventorySearchCommand.Execute(null);
            Assert.Equal(string.Empty, vm.PrivacyInventorySearchQuery);
            Assert.Equal(9, vm.FilteredPrivacyDataAccessInventory.Count);
        });

        await ExecuteOnActorAsync(fixture.Actor, () => vm.ExportDiagnosticsBundleCommand.ExecuteAsync(null));
        var bundleService = fixture.Services.GetRequiredService<DiagnosticsBundleService>();
        Assert.True(File.Exists(bundleService.DefaultBundlePath));
        var exportedJson = await File.ReadAllTextAsync(bundleService.DefaultBundlePath);
        Assert.DoesNotContain("newsletter@weekly-brief.example.com", exportedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Weekly digest subject", exportedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Private newsletter body", exportedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fixture.Root, exportedJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CalendarWorkspace_exposes_Wave12E_CalendarBrowseProjectionSummary_and_ShellScriptDirection_notifies()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w22-cal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        TestLiveUiDispatcher.EnsureInitialized();
        await using var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
            root,
            prefersReducedMotion: true,
            prefersDarkTheme: false,
            liveUiPresentationActor: true));
        try
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w22-cal";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    accountId, "Wave 22 Cal", "w22cal@example.com", "custom-imap-smtp",
                    "imap.example.com", 993, MailTransportSecurity.SslTls,
                    "smtp.example.com", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.AppPassword, "w22cal@example.com",
                    $"mail.account.{accountId}.credential", 100, true,
                    ProductionDefaults.DefaultSyncPolicy,
                    new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null))
                { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
                using var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await store.UpsertAccountAsync(new(accountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);
            }

            var now = DateTimeOffset.UtcNow;
            var todayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 15, 0, 0, TimeSpan.Zero);
            await store.UpsertCalendarEventsAsync([
                new CalendarEvent("evt-w22", "uid-w22@example.com", "Architecture Signoff", todayStart, todayStart.AddHours(1), "Studio", "org@example.com", ["w22cal@example.com"])
            ], CancellationToken.None);

            var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }

            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                var template = new DummyCalendarTemplate();
                vm.OpenCalendarCompanionCommand.Execute(null);
                vm.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
                await vm.UseCalendarDayCommand.ExecuteAsync(null);
            });
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var ready = await TestLiveUiDispatcher.InvokeAsync(() =>
                    vm.IsCalendarWorkspaceVisible &&
                    !vm.IsCalendarLoadingState &&
                    vm.CalendarWorkspaceBrowseProjection is { TotalRows: >= 1, DayBuckets.Count: >= 1 });
                if (ready) break;
                await Task.Delay(20);
            }

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var projection = vm.CalendarWorkspaceBrowseProjection;
                Assert.NotNull(projection);
                Assert.Equal(CalendarBrowsePhase.Ready, projection!.Phase);
                Assert.Equal(CalendarReadCoverage.Complete, projection.Coverage);
                Assert.NotNull(projection.CivilPlan);
                Assert.NotEmpty(projection.DayBuckets);
                Assert.Contains(projection.DayBuckets.SelectMany(b => b.Rows), row => row.Summary == "Architecture Signoff");

                // Wave 12E ScriptDirectionHelper live on ShellLocalization + MainWindowViewModel.
                Assert.Equal(LocaleTextDirection.Unspecified, vm.ShellScriptDirection.Direction);
                Assert.False(vm.IsShellRightToLeft);

                var notified = new List<string>();
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName is not null) notified.Add(args.PropertyName);
                };
                vm.UseEnglishInterfaceLanguageCommand.Execute(null);
                Assert.Contains(nameof(MainWindowViewModel.ShellScriptDirection), notified);
                Assert.Contains(nameof(MainWindowViewModel.IsShellRightToLeft), notified);
                return true;
            });

            var rtlState = TapalLocalizationResources.Create("ar-Arab", AppearancePreferenceReadState.Current);
            Assert.Equal(LocaleTextDirection.RightToLeft, rtlState.ScriptDirection.Direction);
            Assert.True(rtlState.IsRightToLeft);

            var ltrState = TapalLocalizationResources.Create("en-Latn", AppearancePreferenceReadState.Current);
            Assert.Equal(LocaleTextDirection.LeftToRight, ltrState.ScriptDirection.Direction);
            Assert.False(ltrState.IsRightToLeft);

            await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task CleaningAssistant_cockpit_approval_contract_and_stage_steps_verify_CA_CURRENT_03_04()
    {
        await using var fixture = await Wave22UiFixture.CreateAsync(seedMailAndCalendar: true);
        var vm = fixture.ViewModel;

        // Open Cleaning cockpit via Right Rail & Command Palette parity, verify 5-stage progress & exclusion rules.
        await fixture.OnActorAsync(() => vm.OpenCleaningWorkspaceCommand.Execute(null));
        await ExecuteOnActorAsync(fixture.Actor, () => vm.RefreshCleaningAssistantCommand.ExecuteAsync(null));

        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(ShellSection.Clean, vm.SelectedNavigationItem.Section);
            Assert.Equal(5, vm.CleaningStageSteps.Count);
            Assert.NotEmpty(vm.CleaningGroups);

            var highRisk = Assert.Single(vm.CleaningGroups, g => g.Id == "review:high-risk");
            Assert.Equal(nameof(CleaningRiskLevel.High), highRisk.Risk);
            Assert.Equal(0, highRisk.EligibleCount);

            var listGroup = Assert.Single(vm.CleaningGroups, g => g.Title == "List: weekly-brief.example.com");
            Assert.Equal(1, listGroup.EligibleCount);
            vm.SelectedCleaningGroup = listGroup;

            // Destructive trash opens explicit approval confirmation card before any mutation.
            vm.SelectedCleaningAction = Assert.Single(vm.CleaningActionOptions, o => o.ActionKey == "trash");
            Assert.Contains("Destructive actions require confirmation", vm.CleaningAssistantPreview, StringComparison.Ordinal);
        });

        await ExecuteOnActorAsync(fixture.Actor, () => vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsCleaningActionConfirmationOpen);
            vm.CancelCleaningGroupActionCommand.Execute(null);
            Assert.False(vm.IsCleaningActionConfirmationOpen);

            // Switch to non-destructive archive and apply cleanly.
            vm.SelectedCleaningAction = Assert.Single(vm.CleaningActionOptions, o => o.ActionKey == "archive");
        });

        await ExecuteOnActorAsync(fixture.Actor, () => vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        var store = fixture.Services.GetRequiredService<ILocalMailStore>();
        var archivedMsg = await store.ReadMessageAsync("msg-list-clean", CancellationToken.None);
        Assert.NotNull(archivedMsg);
        Assert.Equal("acct-w22-archive", archivedMsg!.Summary.FolderId);

        // Protected high-risk message must still reside safely in inbox.
        var protectedMsg = await store.ReadMessageAsync("msg-tax-protected", CancellationToken.None);
        Assert.NotNull(protectedMsg);
        Assert.Equal("acct-w22-inbox", protectedMsg!.Summary.FolderId);

        // Verify headless refusal on live-view-only Cleaning sender actions.
        await fixture.OnActorAsync(() =>
        {
            vm.SelectedCleaningGroup = Assert.Single(vm.CleaningGroups, g => g.Title == "List: weekly-brief.example.com");
            vm.SelectedCleaningAction = Assert.Single(vm.CleaningActionOptions, o => o.ActionKey == "safe-sender");
        });
        await ExecuteOnActorAsync(fixture.Actor, () => vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
            Assert.Equal("Cleaning sender actions require the live Tapal view", vm.StatusText));
    }

    [Fact]
    public async Task FirstRun_onboarding_and_interactive_offline_sample_walkthrough_verify_CP001_and_CMP001()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w22-onboard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: true,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());

            await ExecuteOnActorAsync(actor, async () =>
            {
                Assert.True(vm.IsFirstRunOnboardingActive);
                Assert.False(vm.HasRealAccounts);
                await vm.OpenSampleMailboxFromWelcomeCommand.ExecuteAsync(null);
                Assert.True(vm.IsSampleWalkthroughVisible);
                Assert.Equal("Sample walkthrough ready", vm.StatusText);

                vm.CloseSampleWalkthroughCommand.Execute(null);
                Assert.False(vm.IsSampleWalkthroughVisible);
            });

            Assert.Empty(await store.ListAccountsAsync(CancellationToken.None));
            Assert.Empty(await store.ListQueuedOperationsAsync(20, CancellationToken.None));
            await ExecuteOnActorAsync(actor, () => vm.DisposeAsync().AsTask());
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, true); } catch { }
        }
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

    private static Task ExecuteOnActorAsync(StatusPresentationHeadlessActor host, Func<Task> asyncAction) =>
        ExecuteOnActorAsync<Task>(host, asyncAction).Unwrap();

    private sealed class StubDiagnosticRootFactory : IExistingPrivateDiagnosticRootFactory
    {
        public int PrepareCount { get; private set; }

        public IRetainedDiagnosticReadRoot PrepareRoot(
            string absoluteDirectory,
            DiagnosticReadRequest firstRequest,
            DiagnosticReadRequest secondRequest,
            IOriginalDiagnosticReadOperation originalOperation)
        {
            PrepareCount++;
            return new ExistingOnlyPrivateDiagnosticRootStub(absoluteDirectory, firstRequest, secondRequest, originalOperation);
        }

        private sealed class ExistingOnlyPrivateDiagnosticRootStub(
            string configuredDirectory,
            DiagnosticReadRequest firstRequest,
            DiagnosticReadRequest secondRequest,
            IOriginalDiagnosticReadOperation originalOperation) : IRetainedDiagnosticReadRoot
        {
            public string ConfiguredDirectory => configuredDirectory;
            public IOriginalDiagnosticReadOperation OriginalOperation => originalOperation;
            public DiagnosticReadRequest FirstRequest => firstRequest;
            public DiagnosticReadRequest SecondRequest => secondRequest;
            public IRetainedDiagnosticReadAttempt FirstAttempt => new StubAttempt();
            public IRetainedDiagnosticReadAttempt SecondAttempt => new StubAttempt();
            public IRetainedDiagnosticReadAttempt Prepare(DiagnosticReadRequest request) => FirstAttempt;
            public DiagnosticReadRootObservation ObserveRootOnce(CancellationToken cancellationToken) =>
                new(DiagnosticReadRootKind.ExistingRetainedRoot, null);
            public int FactCount => 0;
            public DiagnosticReadCallFact ReadFact(int ordinal) => throw new ArgumentOutOfRangeException(nameof(ordinal));
            public Task<DiagnosticReadReturn> ReturnRootOnceAsync() =>
                Task.FromResult(new DiagnosticReadReturn(DiagnosticReadReturnKind.PhysicallyReturned, null));

            private sealed class StubAttempt : IRetainedDiagnosticReadAttempt
            {
                public DiagnosticReadObservation ObserveOnce(CancellationToken cancellationToken) =>
                    new(DiagnosticReadKind.ProvenLeafAbsent, 0, null);
                public void ReadReceivedBytes<TState>(TState state, Innvt.Framework.Abstractions.Buffers.ReadOnlyByteSpanAction<TState> reader) { }
                public int CopyReceivedBytes(Span<byte> exactCallerDestination) => 0;
                public int FactCount => 0;
                public DiagnosticReadCallFact ReadFact(int ordinal) => throw new ArgumentOutOfRangeException(nameof(ordinal));
                public Task<DiagnosticReadReturn> ReturnOnceAsync() =>
                    Task.FromResult(new DiagnosticReadReturn(DiagnosticReadReturnKind.PhysicallyReturned, null));
            }
        }
    }

    private sealed class ImmediateReadOperation : IOriginalDiagnosticReadOperation
    {
        public void RunOriginal(DiagnosticReadOriginalInvocation originalInvocation) =>
            originalInvocation.RunOnce();
    }

    private sealed class Wave22UiFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public StatusPresentationHeadlessActor Actor { get; }
        public MainWindowViewModel ViewModel { get; }

        private Wave22UiFixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            Actor = actor;
            ViewModel = vm;
        }

        public static async Task<Wave22UiFixture> CreateAsync(bool seedMailAndCalendar)
        {
            var root = Path.Combine("/private/tmp", $"tapal-w22-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: true,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            if (seedMailAndCalendar)
            {
                const string accountId = "acct-w22";
                var config = services.GetRequiredService<AccountConfigurationStore>();
                await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
                var draft = new StoredImapSmtpAccount(
                    accountId, "Wave 22 Account", "w22@example.com", "custom-imap-smtp",
                    "imap.example.com", 993, MailTransportSecurity.SslTls,
                    "smtp.example.com", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.AppPassword, "w22@example.com",
                    $"mail.account.{accountId}.credential", 100, true,
                    ProductionDefaults.DefaultSyncPolicy,
                    new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null))
                { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
                using var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await store.UpsertAccountAsync(new(accountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);

                await store.UpsertFoldersAsync([
                    new("acct-w22-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 2),
                    new("acct-w22-archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                    new("acct-w22-trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                    new("acct-w22-junk", accountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0)
                ], CancellationToken.None);

                var now = DateTimeOffset.UtcNow;
                await store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary("msg-list-clean", accountId, "acct-w22-inbox", "newsletter@weekly-brief.example.com", ["w22@example.com"], [],
                            "Weekly digest subject", "Private newsletter body", now.AddHours(-2), false, false, false, null, "t-clean"),
                        "Private newsletter body", null, [], [], false),
                    "raw/msg-list-clean.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    "msg-list-clean",
                    new MemoryStream(Encoding.UTF8.GetBytes("From: newsletter@weekly-brief.example.com\r\nList-Id: <weekly-brief.example.com>\r\nList-Unsubscribe: <mailto:unsub@weekly-brief.example.com>\r\nSubject: Weekly digest subject\r\n\r\nPrivate newsletter body")),
                    CancellationToken.None);

                await store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary("msg-tax-protected", accountId, "acct-w22-inbox", "security@bank-alerts.example.net", ["w22@example.com"], [],
                            "Tax and security verification code", "Do not archive", now.AddHours(-1), false, false, true, null, "t-tax"),
                        "Do not archive", null, [], [], false),
                    "raw/msg-tax-protected.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    "msg-tax-protected",
                    new MemoryStream(Encoding.UTF8.GetBytes("From: security@bank-alerts.example.net\r\nSubject: Tax and security verification code\r\n\r\nDo not archive")),
                    CancellationToken.None);

                var todayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 15, 0, 0, TimeSpan.Zero);
                await store.UpsertCalendarEventsAsync([
                    new CalendarEvent("evt-w22", "uid-w22@example.com", "Architecture Signoff", todayStart, todayStart.AddHours(1), "Studio", "org@example.com", ["w22@example.com"])
                ], CancellationToken.None);
            }

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            return new Wave22UiFixture(root, services, actor, vm);
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(Actor, action);
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(Actor, () => { action(); return true; });

        public async Task WaitUntilOnActorAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Wave 22 UI condition.");
        }

        public async ValueTask DisposeAsync()
        {
            try { await ExecuteOnActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask()); }
            finally
            {
                await Services.DisposeAsync();
                await Actor.CloseAdmission();
                try { Directory.Delete(Root, true); } catch { }
            }
        }
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }
}
