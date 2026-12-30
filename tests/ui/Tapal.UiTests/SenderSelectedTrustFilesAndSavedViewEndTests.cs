// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Innvt.Framework.Chat.Abstractions;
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

[CollectionDefinition("TapalSenderTrustFilesSavedViewEndSequential", DisableParallelization = true)]
public sealed class TapalSenderTrustFilesSavedViewEndCollectionDefinition
{
}

[Collection("TapalSenderTrustFilesSavedViewEndSequential")]
public sealed class SenderSelectedTrustFilesAndSavedViewEndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // TAPAL-SENDER-SELECTED-TRUST-PRECALL-STATUS-END-01, PREWRITE-OWNER-END-01, POSTWRITE-OWNER-END-01:
    // -PRECALL-STATUS: Newer status assignment (including equal choice) before RefreshSelectedSenderTrustStatus refuses old ticket; old marks review.
    // -PREWRITE-OWNER: SelectedSenderTrustStatus PropertyChanging reentry switches pane or selects equal/new status -> refuses old store & safety tail.
    // -POSTWRITE-OWNER: SelectedSenderTrustStatus PropertyChanged or last derived safety callback mutates owner -> remaining callbacks stop & reload fails closed.
    [Fact]
    public async Task SenderSelectedTrust_End01_PrecallStatus_PrewriteOwner_And_PostwriteOwner_StopStaleProjection()
    {
        // 1. PRECALL-STATUS: equal status assignment during SelectedSenderNotificationPreference PropertyChanged before RefreshSelectedSenderTrustStatus.
        await SenderTrustFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            var intercepted = false;
            var newerStatus = "Custom newer sender trust status";
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.SelectedSenderNotificationPreference) && !intercepted)
                {
                    intercepted = true;
                    vm.SelectedSenderTrustStatus = newerStatus;
                    vm.SelectedSenderTrustStatus = newerStatus; // Equal follow-up assignment must still advance status revision.
                }
            };
            await fixture.OnActorAsync(() => vm.PropertyChanged += handler);
            bool loaded;
            try
            {
                loaded = await SenderTrustFixture.ReloadSenderPreferencesAsync(vm);
            }
            finally
            {
                await fixture.OnActorAsync(() => vm.PropertyChanged -= handler);
            }
            Assert.True(intercepted);
            Assert.False(loaded);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(newerStatus, typeof(MainWindowViewModel).GetField("selectedSenderTrustStatus", AllInstanceFlags)!.GetValue(vm));
                Assert.True((bool)typeof(MainWindowViewModel).GetField("senderSettingsViewNeedsReview", AllInstanceFlags)!.GetValue(vm)!);
            });
        });

        // 2. PREWRITE-OWNER: SelectedSenderTrustStatus PropertyChanging switches settings pane -> refuses store & derived tail.
        await SenderTrustFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            await fixture.OnActorAsync(() => vm.ShowSettingsSectionCommand.Execute("safety"));
            var beforeTrust = await fixture.OnActorAsync(() => vm.SelectedSenderTrustStatus);
            var changingFired = false;
            var safetyTailObserved = false;

            PropertyChangingEventHandler changingHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.SelectedSenderTrustStatus) && !changingFired)
                {
                    changingFired = true;
                    vm.SelectedSettingsSection = "general";
                }
            };
            PropertyChangedEventHandler changedHandler = (_, args) =>
            {
                if (changingFired && args.PropertyName == nameof(MainWindowViewModel.MailSafetyOverview))
                {
                    safetyTailObserved = true;
                }
            };

            await fixture.OnActorAsync(() =>
            {
                vm.PropertyChanging += changingHandler;
                vm.PropertyChanged += changedHandler;
            });
            bool loaded;
            try
            {
                loaded = await SenderTrustFixture.ReloadSenderPreferencesAsync(vm);
            }
            finally
            {
                await fixture.OnActorAsync(() =>
                {
                    vm.PropertyChanging -= changingHandler;
                    vm.PropertyChanged -= changedHandler;
                });
            }

            Assert.True(changingFired);
            Assert.False(loaded);
            Assert.False(safetyTailObserved);
            await fixture.OnActorAsync(() =>
            {
                Assert.True((bool)typeof(MainWindowViewModel).GetField("senderSettingsViewNeedsReview", AllInstanceFlags)!.GetValue(vm)!);
                Assert.Equal(beforeTrust, typeof(MainWindowViewModel).GetField("selectedSenderTrustStatus", AllInstanceFlags)!.GetValue(vm));
                Assert.Equal("Sender trust view needs a refresh before relying on this selection.", vm.SelectedSenderTrustStatus);
            });
        });

        // 3. POSTWRITE-OWNER: Last owned safety notification (SettingsSectionOverviewSafetyNote) switches pane -> reload cannot confirm.
        await SenderTrustFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            await fixture.OnActorAsync(() => vm.ShowSettingsSectionCommand.Execute("safety"));
            var postFired = false;
            PropertyChangedEventHandler changedHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.SettingsSectionOverviewSafetyNote) && !postFired)
                {
                    postFired = true;
                    vm.SelectedSettingsSection = "mail";
                }
            };
            await fixture.OnActorAsync(() => vm.PropertyChanged += changedHandler);
            bool loaded;
            try
            {
                loaded = await SenderTrustFixture.ReloadSenderPreferencesAsync(vm);
            }
            finally
            {
                await fixture.OnActorAsync(() => vm.PropertyChanged -= changedHandler);
            }
            Assert.True(postFired);
            Assert.False(loaded);
            await fixture.OnActorAsync(() =>
                Assert.True((bool)typeof(MainWindowViewModel).GetField("senderSettingsViewNeedsReview", AllInstanceFlags)!.GetValue(vm)!));
        });
    }

    // FILES-SOURCE-ROW-INTENT-END-01 & 04:
    // -01: While Files Source Mail awaits VerifyAttachmentSourceAsync, Preview/Save/Open/Recover/UseInComposer on same row reserves rowActionIntent;
    //      old source request stops before Mail navigation or stale hold.
    // -04: Older Source Mail check returns Verified=false after newer Files feedback (including equal string) -> refuses old failure notice.
    [Fact]
    public async Task FilesSourceRowIntent_End01_And_04_SharedActionReservation_And_FeedbackTicketRefusal()
    {
        var verifyEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource<AttachmentSourceVerificationReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateVerify = false;

        await FilesRowFixture.RunAsync(
            onVerifySource: async (inner, item, ct) =>
            {
                if (gateVerify)
                {
                    verifyEntered.TrySetResult(true);
                    return await releaseVerify.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                return await inner.VerifyAttachmentSourceAsync(item, ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OpenFilesReadyAsync();
                var row = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems));
                var filesCompanion = await fixture.OnActorAsync(() => vm.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Files));

                // 1. FILES-SOURCE-ROW-INTENT-END-01: Test competing action variants (Preview, Save, Open, Recover, UseInComposer)
                foreach (var competingKind in new[] { "preview", "save", "open", "recover", "composer" })
                {
                    verifyEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    releaseVerify = new TaskCompletionSource<AttachmentSourceVerificationReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
                    gateVerify = true;

                    var sourceTask = await fixture.OnActorAsync(() => row.OpenSourceCommand.ExecuteAsync(null));
                    await verifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    gateVerify = false;
                    var actionTask = await fixture.OnActorAsync(() => competingKind switch
                    {
                        "preview" => row.AttachmentActions.PreviewCommand.ExecuteAsync(null),
                        "save" => row.AttachmentActions.SaveCommand.ExecuteAsync(null),
                        "open" => row.AttachmentActions.OpenCommand.ExecuteAsync(null),
                        "recover" => row.AttachmentActions.RecoverCommand.ExecuteAsync(null),
                        _ => row.UseInComposerCommand.ExecuteAsync(null)
                    });

                    // Release old Source Mail verification -> must NOT navigate out of Files.
                    releaseVerify.TrySetResult(new AttachmentSourceVerificationReceipt(AttachmentSourceVerificationStatus.Verified));
                    await sourceTask;
                    await actionTask;

                    await fixture.OnActorAsync(() => Assert.Same(filesCompanion, vm.SelectedCompanionItem));
                    await fixture.OpenFilesReadyAsync();
                    row = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems));
                }

                // 2. FILES-SOURCE-ROW-INTENT-END-04: Non-Verified source return after equal newer feedback refuses stale failure notice.
                verifyEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseVerify = new TaskCompletionSource<AttachmentSourceVerificationReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
                gateVerify = true;

                var oldSourceTask = await fixture.OnActorAsync(() => row.OpenSourceCommand.ExecuteAsync(null));
                await verifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                const string newerFeedback = "User confirmed latest Files notice";
                await fixture.OnActorAsync(() =>
                {
                    typeof(MainWindowViewModel).GetProperty("AttachmentMemoryFeedback", AllInstanceFlags)!
                        .SetValue(vm, newerFeedback);
                    typeof(MainWindowViewModel).GetProperty("AttachmentMemoryFeedback", AllInstanceFlags)!
                        .SetValue(vm, newerFeedback); // Equal follow-up choice
                });

                releaseVerify.TrySetResult(new AttachmentSourceVerificationReceipt(AttachmentSourceVerificationStatus.Held));
                await oldSourceTask;

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(newerFeedback, vm.AttachmentMemoryFeedback);
                    Assert.Same(filesCompanion, vm.SelectedCompanionItem);
                });
            });
    }

    // SAVED-VIEW-EDIT-FILTERS-END-01 & SAVED-VIEW-MANAGEMENT-END-01:
    // -EDIT-FILTERS-END-01: UpdateSelectedSavedSearchFiltersCommand updates selected view preserving Id/Name/AccountScope/position/Subject,
    //  keeps active query unchanged until explicit Apply, refuses missing/replaced account/ImportedOnly conflict, and persists across restart.
    // -MANAGEMENT-END-01: RenameSelectedSavedSearchCommand preserves Id/filters/position; blank/case-insensitive collisions refuse;
    //  equal name is no-op; case-only rename persists cleanly across restart.
    [Fact]
    public async Task SavedView_EditFilters_And_RenameManagement_PersistAndHoldSafely()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-saved-view-end-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string targetId;
            await using (var first = await SavedViewFixture.CreateAsync(root, seedData: true))
            {
                var vm = first.ViewModel;
                await first.OnActorAsync(async () =>
                {
                    var work = Assert.Single(vm.Accounts, a => a.Id == "acct-work");
                    vm.SelectedAccount = work;
                    vm.SaveSearchForCurrentAccount = true;
                    vm.SavedSearchName = "Work Alerts";
                    vm.AdvancedSearchSubject = "Initial Subject";
                    await vm.SaveSearchCommand.ExecuteAsync(null);

                    vm.SavedSearchName = "Second View";
                    vm.AdvancedSearchSubject = "Other";
                    await vm.SaveSearchCommand.ExecuteAsync(null);

                    var alerts = Assert.Single(vm.SavedSearches, s => s.Name == "Work Alerts");
                    targetId = alerts.Id;
                    var originalIndex = vm.SavedSearches.IndexOf(alerts);

                    // SAVED-VIEW-EDIT-FILTERS-END-01: UpdateSelectedSavedSearchFilters updates stored facets without changing active query or Name/Id/AccountScope/position.
                    vm.SelectedSavedSearch = alerts;
                    vm.SearchText = "quarterly";
                    vm.AdvancedSearchSubject = "Updated Budget";
                    vm.AdvancedSearchUnreadOnly = true;
                    await vm.UpdateSelectedSavedSearchFiltersCommand.ExecuteAsync(null);

                    var updated = Assert.Single(vm.SavedSearches, s => s.Id == targetId);
                    Assert.Equal("Work Alerts", updated.Name);
                    Assert.Equal("acct-work", updated.AccountScope?.AccountId);
                    Assert.Equal("Updated Budget", updated.Subject);
                    Assert.Equal("quarterly", updated.SearchText);
                    Assert.True(updated.UnreadOnly);
                    Assert.Equal(originalIndex, vm.SavedSearches.IndexOf(updated));
                    Assert.Null(vm.ActiveSavedSearchAccountScope);

                    // Incompatible ImportedOnly refused for account-scoped view.
                    vm.SelectedSavedSearch = updated;
                    vm.AdvancedSearchImportedOnly = true;
                    await vm.UpdateSelectedSavedSearchFiltersCommand.ExecuteAsync(null);
                    Assert.False(Assert.Single(vm.SavedSearches, s => s.Id == targetId).ImportedOnly);
                    vm.AdvancedSearchImportedOnly = false;

                    // SAVED-VIEW-MANAGEMENT-END-01: Blank and case-insensitive collisions refuse; exact equal no-op; case-only rename intentional.
                    vm.SelectedSavedSearch = updated;
                    vm.SavedSearchName = "   ";
                    await vm.RenameSelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("Work Alerts", Assert.Single(vm.SavedSearches, s => s.Id == targetId).Name);

                    vm.SavedSearchName = "second view"; // Case-insensitive collision with "Second View"
                    await vm.RenameSelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("Work Alerts", Assert.Single(vm.SavedSearches, s => s.Id == targetId).Name);

                    vm.SavedSearchName = "Work Alerts"; // Exact equal no-op
                    await vm.RenameSelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("Work Alerts", Assert.Single(vm.SavedSearches, s => s.Id == targetId).Name);

                    vm.SavedSearchName = "work alerts"; // Case-only rename intentional!
                    await vm.RenameSelectedSavedSearchCommand.ExecuteAsync(null);
                    var renamed = Assert.Single(vm.SavedSearches, s => s.Id == targetId);
                    Assert.Equal("work alerts", renamed.Name);
                    Assert.Equal("Updated Budget", renamed.Subject);
                    Assert.Equal(originalIndex, vm.SavedSearches.IndexOf(renamed));
                });
            }

            // Reopen encrypted library after restart and verify exact persisted updates + Apply works.
            await using (var second = await SavedViewFixture.CreateAsync(root, seedData: false))
            {
                var vm = second.ViewModel;
                await second.OnActorAsync(async () =>
                {
                    var reopened = Assert.Single(vm.SavedSearches, s => s.Name == "work alerts");
                    Assert.Equal("Updated Budget", reopened.Subject);
                    Assert.Equal("quarterly", reopened.SearchText);
                    Assert.True(reopened.UnreadOnly);
                    Assert.Equal("acct-work", reopened.AccountScope?.AccountId);

                    vm.SelectedSavedSearch = reopened;
                    await vm.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("acct-work", vm.ActiveSavedSearchAccountScope?.AccountId);
                    Assert.Equal("Updated Budget", vm.AdvancedSearchSubject);
                });
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class SenderTrustFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        public MainWindowViewModel ViewModel { get; }

        private SenderTrustFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            this.root = root;
            this.services = services;
            ViewModel = vm;
        }

        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return Task.CompletedTask; });
        public Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public static async Task<bool> ReloadSenderPreferencesAsync(MainWindowViewModel vm) =>
            await TestLiveUiDispatcher.InvokeAsync(() =>
                (Task<bool>)typeof(MainWindowViewModel).GetMethod("ReloadSenderPreferencesAsync", AllInstanceFlags)!
                    .Invoke(vm, [CancellationToken.None, null])!);

        public static async Task RunAsync(Func<SenderTrustFixture, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = Path.Combine(Path.GetTempPath(), $"tapal-sender-trust-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            await store.UpsertAccountAsync(new MailAccount("acct-1", "Test", "test@example.com", MailProviderKind.ImapSmtp, true), CancellationToken.None);
            await store.UpsertFoldersAsync([new MailFolder("inbox", "acct-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)], CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(new MailMessageSummary("msg-1", "acct-1", "inbox", "maya@example.com", ["test@example.com"], [], "Hi", "Preview", DateTimeOffset.UtcNow, false, false, false, null, "1"), "Body", null, [], [], false),
                null,
                CancellationToken.None);
            await services.GetRequiredService<SenderPreferenceService>().SavePreferenceAsync("maya@example.com", "Maya", SenderPreferenceKind.Safe, "Trusted", CancellationToken.None);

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

            await using var fixture = new SenderTrustFixture(root, services, vm);
            await body(fixture);
        }

        public async ValueTask DisposeAsync()
        {
            await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            await services.DisposeAsync();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    public interface IFilesRowCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IClaimedProviderCompletionStore,
        IMailSourceLifetimeVerificationService,
        IFolderMetadataWriteStore,
        IAgentAuditStore,
        IProviderMessageIdentityStore,
        IHistoricalMailOwnershipObserver,
        ILocalJournalStore,
        IPeerChatHistoryStore,
        IImapHistoricalHeaderStore,
        IAttachmentSourceVerificationService,
        IMailSubscriptionCatalogueStore,
        IOriginalMailingListFrozenCohortStore,
        IOriginalMailSubscriptionCurrentActionsStore,
        IMailFutureRoutingLedgerStore,
        ITrackedSendHistoryRemovalStore,
        IRestoredAccountReservationStore,
        IAccountRemovalSqlIntentStore,
        IAccountRemovalSqlEvidenceStore,
        IProviderContentFetchStore,
        IProviderCommittedInboxPublicationStore,
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore
    {
    }

    public class FilesRowStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IAttachmentSourceVerificationService, AttachmentMemoryItem, CancellationToken, Task<AttachmentSourceVerificationReceipt>>? onVerifySource;

        public static IFilesRowCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IAttachmentSourceVerificationService, AttachmentMemoryItem, CancellationToken, Task<AttachmentSourceVerificationReceipt>>? onVerifySource)
        {
            var proxy = Create<IFilesRowCompositeStore, FilesRowStoreProxy>();
            var state = (FilesRowStoreProxy)(object)proxy;
            state.inner = inner;
            state.onVerifySource = onVerifySource;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IAttachmentSourceVerificationService.VerifyAttachmentSourceAsync) &&
                onVerifySource is not null &&
                args is [AttachmentMemoryItem item, CancellationToken ct])
            {
                return onVerifySource((IAttachmentSourceVerificationService)inner, item, ct);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                return null;
            }
        }
    }

    private sealed class FilesRowFixture : IAsyncDisposable
    {
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(actor, () => { action(); return true; });
        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        private readonly StatusPresentationHeadlessActor actor;
        private readonly string root;
        private readonly ServiceProvider services;
        private int disposed;
        public MainWindowViewModel ViewModel { get; }

        private FilesRowFixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel vm)
        {
            this.root = root;
            this.services = services;
            this.actor = actor;
            ViewModel = vm;
        }

        public async Task OpenFilesReadyAsync()
        {
            await OnActorAsync(() => ViewModel.OpenFilesCompanionCommand.Execute(null));
            var companionLoad = await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync());
            await companionLoad;
            var searchTask = await OnActorAsync(() => ViewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
            await searchTask;
            await OnActorAsync(() => Assert.True(ViewModel.AttachmentMemoryItems.Count >= 1));
        }

        public static async Task RunAsync(
            Func<IAttachmentSourceVerificationService, AttachmentMemoryItem, CancellationToken, Task<AttachmentSourceVerificationReceipt>> onVerifySource,
            Func<FilesRowFixture, Task> body)
        {
            var actor = new StatusPresentationHeadlessActor();
            var root = Path.Combine(Path.GetTempPath(), $"tapal-files-intent-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);

            await ProvisionAccountAsync(services, innerStore, "acct-files", "Files Mail", "files@example.com");
            await innerStore.UpsertFoldersAsync(
                [new MailFolder("files-inbox", "acct-files", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);
            await innerStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        Id: "msg-files-1",
                        AccountId: "acct-files",
                        FolderId: "files-inbox",
                        From: "sender@example.com",
                        To: ["files@example.com"],
                        Cc: [],
                        Subject: "Source Subject",
                        BodyPreview: "Body",
                        Date: DateTimeOffset.UtcNow,
                        IsRead: true,
                        IsFlagged: false,
                        HasAttachments: true,
                        ThreadId: "thread-msg-files-1",
                        ProviderMessageId: "1"),
                    PlainTextBody: "Body",
                    HtmlBody: "<p>Body</p>",
                    Parts: [new MimePart("text/plain", null, 12, "parts/msg-files-1.txt")],
                    Attachments: [],
                    IsBodyTruncated: false),
                "raw/msg-files-1.eml",
                CancellationToken.None);
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("hello world!"));
            _ = await innerStore.SaveAttachmentAsync("msg-files-1", "report.txt", "text/plain", stream, CancellationToken.None);

            var wrapped = FilesRowStoreProxy.Wrap(innerStore, onVerifySource);
            var vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, wrapped, actor));
            var initTask = await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }

            await using var fixture = new FilesRowFixture(root, services, actor, vm);
            await body(fixture);
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor actor, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = actor.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                throw new InvalidOperationException($"Headless presentation actor refused turn: {submission.Admission}.");
            }
            var outcome = await submission.Receipt.Settlement;
            Assert.Equal(StatusActorTurnOutcome.Completed, outcome);
            return await tcs.Task;
        }

        private static MainWindowViewModel CreateViewModel(ServiceProvider services, IFilesRowCompositeStore store, StatusPresentationHeadlessActor actor) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                store,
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
                services.GetRequiredService<OnboardingStateStore>(),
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
                attachmentMemoryService: store,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor,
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

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }
            try
            {
                var disposeTask = await ExecuteOnActorAsync(actor, () => ViewModel.DisposeAsync().AsTask());
                await disposeTask;
            }
            finally
            {
                await services.DisposeAsync();
                await actor.CloseAdmission();
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }

    // SAVED-VIEW-MANAGEMENT-END-02:
    // Duplicate selected saved view while current editor form has unrelated unsaved filters:
    // copies stored immutable definition, mints one unique ID/name, leaves live form & storage un-applied,
    // supports explicit Apply of the duplicate, and persists long RTL/localized names across restart.
    [Fact]
    public async Task SavedView_End02_DuplicateSelectedView_PreservesImmutableFilters_IsolatesLiveEdits_And_PersistsAcrossRestart()
    {
        var root = Directory.CreateTempSubdirectory("tapal-saved-view-dup-").FullName;
        try
        {
            await using (var fixture = await SavedViewFixture.CreateAsync(root, seedData: true))
            {
                var vm = fixture.ViewModel;
                string workId = string.Empty;
                const string rtlDuplicateName = "البحث المحفوظ المكرر — עבודה עם מסננים ארוכים جدا 2026";
                string duplicateId = string.Empty;

                await fixture.OnActorAsync(async () =>
                {
                    vm.SearchText = "invoice";
                    vm.AdvancedSearchFrom = "alice@example.com";
                    vm.SavedSearchName = "Work view";
                    await vm.SaveSearchCommand.ExecuteAsync(null);

                    vm.SearchText = string.Empty;
                    vm.AdvancedSearchFrom = string.Empty;
                    vm.AdvancedSearchFlaggedOnly = true;
                    vm.SavedSearchName = "Urgent";
                    await vm.SaveSearchCommand.ExecuteAsync(null);

                    var work = Assert.Single(vm.SavedSearches, s => s.Name == "Work view");
                    workId = work.Id;
                    vm.SelectedSavedSearch = work;

                    // Put completely different unsaved filters into the live form before Duplicate.
                    vm.SearchText = "unsaved-live-query";
                    vm.AdvancedSearchFrom = "unrelated@example.com";
                    vm.AdvancedSearchFlaggedOnly = true;
                    vm.SavedSearchName = rtlDuplicateName;

                    await vm.DuplicateSelectedSavedSearchCommand.ExecuteAsync(null);

                    Assert.Equal(3, vm.SavedSearches.Count);
                    var originalStill = Assert.Single(vm.SavedSearches, s => s.Id == workId);
                    Assert.Equal("Work view", originalStill.Name);
                    Assert.Contains(vm.SavedSearches, s => s.Name == "Urgent");

                    var duplicate = Assert.Single(vm.SavedSearches, s => s.Name == rtlDuplicateName);
                    duplicateId = duplicate.Id;
                    Assert.NotEqual(workId, duplicateId);
                    Assert.Equal("invoice", duplicate.SearchText);
                    Assert.Equal("alice@example.com", duplicate.From);
                    Assert.False(duplicate.FlaggedOnly);

                    // Duplicate must not implicitly overwrite or Apply over the live editor form.
                    Assert.Equal("unsaved-live-query", vm.SearchText);
                    Assert.Equal("unrelated@example.com", vm.AdvancedSearchFrom);
                    Assert.Same(duplicate, vm.SelectedSavedSearch);

                    await vm.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("invoice", vm.SearchText);
                    Assert.Equal("alice@example.com", vm.AdvancedSearchFrom);
                    Assert.False(vm.AdvancedSearchFlaggedOnly);
                });

                await using var restarted = await SavedViewFixture.CreateAsync(root, seedData: false);
                await restarted.OnActorAsync(async () =>
                {
                    var reloadedDup = Assert.Single(
                        restarted.ViewModel.SavedSearches,
                        s => s.Id == duplicateId && s.Name == rtlDuplicateName);
                    Assert.Equal("invoice", reloadedDup.SearchText);
                    Assert.Equal("alice@example.com", reloadedDup.From);
                    Assert.False(reloadedDup.FlaggedOnly);
                    Assert.Contains(restarted.ViewModel.SavedSearches, s => s.Id == workId && s.Name == "Work view");
                    Assert.Contains(restarted.ViewModel.SavedSearches, s => s.Name == "Urgent");
                    await Task.CompletedTask;
                });
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class SavedViewFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        public MainWindowViewModel ViewModel { get; }

        private SavedViewFixture(ServiceProvider services, MainWindowViewModel vm)
        {
            this.services = services;
            ViewModel = vm;
        }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public static async Task<SavedViewFixture> CreateAsync(string root, bool seedData)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            if (seedData)
            {
                await ProvisionAccountAsync(services, store, "acct-work", "Work", "work@example.com");
                await store.UpsertFoldersAsync(
                    [new MailFolder("work-inbox", "acct-work", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                    CancellationToken.None);
                await store.UpsertMessageAsync(
                    new MailMessage(new MailMessageSummary("msg-w1", "acct-work", "work-inbox", "a@example.com", ["work@example.com"], [], "Updated Budget", "Q4", DateTimeOffset.UtcNow, false, false, false, null, "1"), "Q4", null, [], [], false),
                    null,
                    CancellationToken.None);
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

            return new SavedViewFixture(services, vm);
        }

        public async ValueTask DisposeAsync()
        {
            await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            await services.DisposeAsync();
        }
    }

    private static async Task ProvisionAccountAsync(
        ServiceProvider services,
        ILocalMailStore store,
        string accountId,
        string displayName,
        string emailAddress)
    {
        var configuration = services.GetRequiredService<AccountConfigurationStore>();
        var account = new StoredImapSmtpAccount(
            accountId,
            displayName,
            emailAddress,
            "custom-imap-smtp",
            "imap.example.com",
            993,
            MailTransportSecurity.SslTls,
            "smtp.example.com",
            465,
            MailTransportSecurity.SslTls,
            MailAuthenticationKind.AppPassword,
            emailAddress,
            $"secret-{accountId}",
            100,
            true)
        {
            SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
        };
        await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
        using var provisioning = await configuration.BeginImapProvisioningAsync(account, owner, CancellationToken.None);
        var issued = provisioning.Account;
        await configuration.SaveAsync(issued, CancellationToken.None, owner);
        await store.UpsertAccountAsync(
            new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = issued.AccountIncarnationId
            },
            CancellationToken.None);
    }
}
