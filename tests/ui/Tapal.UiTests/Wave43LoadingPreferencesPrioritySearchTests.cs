// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class Wave43LoadingPreferencesPrioritySearchTests
{
    private const string LocalStoreKeyName = "tapal.local-store.key";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly FieldInfo IsPriorityDispatchingField =
        typeof(MainWindowViewModel).GetField("isPriorityPersonNotificationDispatching", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "isPriorityPersonNotificationDispatching");

    private static readonly FieldInfo ViewingPreferencesProjectionHeldField =
        typeof(MainWindowViewModel).GetField("viewingPreferencesProjectionHeld", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "viewingPreferencesProjectionHeld");

    private static readonly FieldInfo AppearanceSaveLockField =
        typeof(MainWindowViewModel).GetField("appearancePreferenceSaveLock", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "appearancePreferenceSaveLock");

    private static readonly FieldInfo ViewingDensityLastReceiptField =
        typeof(MainWindowViewModel).GetField("viewingDensityLastDurableReceipt", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "viewingDensityLastDurableReceipt");

    private static readonly FieldInfo AppearanceEditRevisionField =
        typeof(MainWindowViewModel).GetField("appearancePreferenceEditRevision", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "appearancePreferenceEditRevision");

    private static readonly FieldInfo AppearanceLastReceiptField =
        typeof(MainWindowViewModel).GetField("appearancePreferenceLastDurableReceipt", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "appearancePreferenceLastDurableReceipt");

    [Fact]
    public void LoadingStateViewModel_atomic_transitions_expected_witness_cas_and_notification_debt_replay_L1023()
    {
        var loading = new LoadingStateViewModel(LoadingStateKind.Empty, "Mailbox", "Initial");
        var observedSnapshots = new List<(LoadingStateKind State, string Detail)>();

        loading.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(LoadingStateViewModel.State) or nameof(LoadingStateViewModel.Detail))
            {
                observedSnapshots.Add((loading.State, loading.Detail));
            }
        };

        var loadingReceipt = loading.TrySetLoadingOwned("Loading mailbox...", static () => true);
        Assert.Equal(LoadingStateTransitionKind.CommittedCurrent, loadingReceipt.Kind);
        Assert.True(loadingReceipt.IsConfirmed);
        Assert.Equal(LoadingStateKind.Loading, loading.State);
        Assert.Equal("Loading mailbox...", loading.Detail);
        // Atomic snapshot: every notification observes both State and Detail together.
        Assert.All(observedSnapshots, snap =>
        {
            Assert.Equal(LoadingStateKind.Loading, snap.State);
            Assert.Equal("Loading mailbox...", snap.Detail);
        });

        var witnessAfterLoad = loading.CaptureTransitionWitness();
        Assert.True(loading.OwnsTransitionWitness(witnessAfterLoad));

        // Refused predicate leaves state intact with HeldBeforeCommit.
        var heldRefusal = loading.TrySetEmptyOwned("Should not commit", static () => false);
        Assert.Equal(LoadingStateTransitionKind.HeldBeforeCommit, heldRefusal.Kind);
        Assert.False(heldRefusal.IsConfirmed);
        Assert.Equal(LoadingStateKind.Loading, loading.State);

        // Observer fault on PropertyChanging prevents Ready commit and retains prior Loading state.
        void ThrowOnChanging(object? sender, PropertyChangingEventArgs args)
        {
            if (args.PropertyName == nameof(LoadingStateViewModel.State))
                throw new InvalidOperationException("Simulated Ready changing fault");
        }

        Exception? capturedFailure = null;
        loading.PropertyChanging += ThrowOnChanging;
        try
        {
            var readyFailed = loading.TrySetReadyOwned(
                "Ready",
                static () => true,
                witnessAfterLoad,
                out var admittedOnChangingFail,
                ex => capturedFailure ??= ex);
            Assert.Equal(LoadingStateTransitionKind.HeldBeforeCommit, readyFailed.Kind);
            Assert.IsType<InvalidOperationException>(readyFailed.NotificationFailure);
            Assert.Same(readyFailed.NotificationFailure, capturedFailure);
            Assert.Equal(LoadingStateKind.Loading, loading.State);

            // Stale witness after CAS increment cannot commit later Ready.
            var staleReady = loading.TrySetReadyOwned(
                "Stale ready",
                static () => true,
                witnessAfterLoad,
                out _,
                null);
            Assert.Equal(LoadingStateTransitionKind.HeldBeforeCommit, staleReady.Kind);

            // ErrorAfterFailure commits atomic Error even when PropertyChanging throws, clearing stale Ready.
            Assert.NotNull(admittedOnChangingFail);
            var errorAfterFailure = loading.TrySetErrorAfterFailureOwned(
                "Recovered error",
                static () => true,
                admittedOnChangingFail!.Value,
                out var admittedError,
                ex => capturedFailure = ex);
            Assert.Equal(LoadingStateTransitionKind.CommittedViewUnconfirmed, errorAfterFailure.Kind);
            Assert.Equal(LoadingStateKind.Error, loading.State);
            Assert.Equal("Recovered error", loading.Detail);
            Assert.NotNull(admittedError);
        }
        finally
        {
            loading.PropertyChanging -= ThrowOnChanging;
        }

        // Next clean owned transition replays debt and confirms cleanly.
        var recovered = loading.TrySetReadyOwned(
            "Mailbox ready",
            static () => true,
            loading.CaptureTransitionWitness(),
            out var confirmedWitness,
            null);
        Assert.Equal(LoadingStateTransitionKind.CommittedCurrent, recovered.Kind);
        Assert.True(recovered.IsConfirmed);
        Assert.NotNull(confirmedWitness);
        Assert.Equal(LoadingStateKind.Ready, loading.State);
        Assert.Equal("Mailbox ready", loading.Detail);

        // Notification debt replay across PropertyChanged fault.
        var throwOnDetailChanged = true;
        void FaultDetailChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (throwOnDetailChanged && args.PropertyName == nameof(LoadingStateViewModel.Detail))
                throw new InvalidOperationException("Detail observer fault");
        }

        loading.PropertyChanged += FaultDetailChanged;
        try
        {
            var unconfirmed = loading.TrySetLoadingOwned("Refreshing...", static () => true);
            Assert.Equal(LoadingStateTransitionKind.CommittedViewUnconfirmed, unconfirmed.Kind);
            Assert.IsType<InvalidOperationException>(unconfirmed.NotificationFailure);

            // Legacy SetLoading throws NotificationFailure instead of swallowing.
            Assert.Throws<InvalidOperationException>(() => loading.SetEmpty("Legacy throws"));
        }
        finally
        {
            loading.PropertyChanged -= FaultDetailChanged;
        }

        throwOnDetailChanged = false;
        var finalClean = loading.TrySetReadyOwned(
            "Settled ready",
            static () => true,
            loading.CaptureTransitionWitness(),
            out _,
            null);
        Assert.Equal(LoadingStateTransitionKind.CommittedCurrent, finalClean.Kind);
    }

    [Fact]
    public async Task Joined_viewing_and_appearance_preferences_actor_capture_reset_supersession_and_producer_join_L1029()
    {
        await using var fixture = await Wave43Cluster2Fixture.CreateAsync(useLiveUiDispatcher: true);

        await fixture.SeedImapAccountAsync("acct-w43-pref");
        await fixture.SeedMessageAsync("acct-w43-pref", "msg-pref-1", "a@example.test", "Pref Mail", "Body", isRead: false);
        await fixture.InitializeAndOpenMailAsync();

        var vm = fixture.ViewModel;

        // Exercise all 7 viewing commands + Density + Theme commands cleanly.
        await (await fixture.OnActorAsync(() => vm.UseConversationGroupingCommand.ExecuteAsync(null)));
        await (await fixture.OnActorAsync(() => vm.UseThreePreviewLinesCommand.ExecuteAsync(null)));
        await (await fixture.OnActorAsync(() => vm.MarkOpenedMessagesReadCommand.ExecuteAsync(null)));
        await (await fixture.OnActorAsync(() => vm.UseCompactReaderHeaderCommand.ExecuteAsync(null)));
        await (await fixture.OnActorAsync(() => vm.ShowRawAddressesCommand.ExecuteAsync(null)));
        await (await fixture.OnActorAsync(() => vm.UseQuietUnreadRowsCommand.ExecuteAsync(null)));
        await (await fixture.OnActorAsync(() => vm.HideReaderSummaryPreviewCommand.ExecuteAsync(null)));

        await fixture.OnActorAsync(() =>
        {
            vm.UseDarkThemeCommand.Execute(null);
            vm.UseHighDensityCommand.Execute(null);
            Assert.True(vm.IsConversationGroupingEnabled);
            Assert.Equal(3, vm.MessagePreviewLineCount);
            Assert.True(vm.MarkSelectedMessageRead);
            Assert.Equal(MailViewingPreferenceService.CompactReaderHeaderMode, vm.ReaderHeaderMode);
            Assert.False(vm.UseSmartAddresses);
            Assert.False(vm.EmphasizeUnreadMessages);
            Assert.False(vm.ShowReaderSummaryPreview);
            Assert.Equal(ThemeMode.Dark, vm.SelectedThemeMode);
            Assert.Equal(UiDensity.HighDensity, vm.SelectedDensity);
            return true;
        });

        // Verify observer fault on ViewingSettings sets hold, and next clean edit replays debt and clears hold.
        await fixture.OnActorAsync(() =>
        {
            var throwOnce = true;
            void FaultOnChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (throwOnce && e.PropertyName == nameof(MainWindowViewModel.MessagePreviewLineCount))
                {
                    throwOnce = false;
                    throw new InvalidOperationException("Observer fault on viewing property");
                }
            }

            vm.PropertyChanged += FaultOnChanged;
            try
            {
                Assert.Throws<InvalidOperationException>(() => vm.MessagePreviewLineCount = 2);
                Assert.Equal(2, vm.MessagePreviewLineCount);
            }
            finally
            {
                vm.PropertyChanged -= FaultOnChanged;
            }
            return true;
        });

        await (await fixture.OnActorAsync(() => vm.UseOnePreviewLineCommand.ExecuteAsync(null)));
        Assert.False(await fixture.OnActorAsync(() => (bool)ViewingPreferencesProjectionHeldField.GetValue(vm)!));

        // Ensure earlier dark-theme / high-density saves settle completely before holding the shared appearance gate.
        var appearanceGate = (SemaphoreSlim)AppearanceSaveLockField.GetValue(vm)!;
        await fixture.WaitUntilOnActorAsync(() =>
        {
            var expectedEdit = (long)AppearanceEditRevisionField.GetValue(vm)!;
            var lastReceipt = AppearanceLastReceiptField.GetValue(vm);
            return lastReceipt is not null &&
                   (long)lastReceipt.GetType().GetProperty("Edit")!.GetValue(lastReceipt)! == expectedEdit &&
                   (bool)lastReceipt.GetType().GetProperty("Acknowledged")!.GetValue(lastReceipt)! &&
                   appearanceGate.CurrentCount == 1;
        }, () => $"Pre-reset appearance save did not settle: edit={AppearanceEditRevisionField.GetValue(vm)}, gate={appearanceGate.CurrentCount}");
        await Task.Delay(50);

        // Verify ResetAppearanceSettingsCommand supersedes ResetViewingSettingsCommand while shared appearance gate is held.
        await appearanceGate.WaitAsync(DefaultTimeout);
        Task viewingResetTask = null!;
        Task appearanceResetTask = null!;
        try
        {
            await fixture.OnActorAsync(() =>
            {
                viewingResetTask = vm.ResetViewingSettingsCommand.ExecuteAsync(null);
                appearanceResetTask = vm.ResetAppearanceSettingsCommand.ExecuteAsync(null);
                return true;
            });
            // Let ResetViewing reach its density wait / skip receipt check deterministically.
            await Task.Delay(50);
        }
        finally
        {
            appearanceGate.Release();
        }

        await Task.WhenAll(viewingResetTask, appearanceResetTask).WaitAsync(DefaultTimeout);

        var densityReceipt = ViewingDensityLastReceiptField.GetValue(vm);
        Assert.NotNull(densityReceipt);
        var outcomeName = densityReceipt!.GetType().GetProperty("Outcome")!.GetValue(densityReceipt)?.ToString();
        Assert.Equal("SkippedForNewerAppearanceIntent", outcomeName);

        await fixture.WaitUntilOnActorAsync(
            () => vm.SelectedThemeMode == ThemeMode.Light &&
                  vm.SelectedDensity == UiDensity.Comfortable &&
                  !vm.IsConversationGroupingEnabled &&
                  vm.UseSmartAddresses,
            () => $"Reset check failed: theme={vm.SelectedThemeMode}, density={vm.SelectedDensity}, conv={vm.IsConversationGroupingEnabled}, smart={vm.UseSmartAddresses}, status='{vm.StatusText}'");
    }

    [Fact]
    public async Task Priority_person_notification_owner_respects_quiet_revocation_pending_sql_mutation_and_busy_non_rebaseline_L1050()
    {
        var contactScanPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseContactScan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextContactScan = false;

        await using var fixture = await Wave43Cluster2Fixture.CreateAsync(
            onSecretReadAsync: async (name, ct, innerRead) =>
            {
                if (pauseNextContactScan &&
                    string.Equals(name, LocalStoreKeyName, StringComparison.Ordinal) &&
                    !contactScanPaused.Task.IsCompleted)
                {
                    pauseNextContactScan = false;
                    contactScanPaused.TrySetResult(true);
                    await releaseContactScan.Task.WaitAsync(DefaultTimeout, ct);
                }

                return await innerRead(ct);
            });

        var store = Assert.IsType<SqliteLocalMailStore>(fixture.Store);
        await fixture.Services.GetRequiredService<NotificationPreferenceService>().SaveAsync(
            NotificationPreferenceService.Defaults() with
            {
                PrivacyMode = "Sender and subject",
                QuietHoursEnabled = false,
                NotifyPriorityPeople = true
            },
            CancellationToken.None);

        await fixture.SeedImapAccountAsync("acct-w43-prio");
        await store.UpsertContactsAsync(
            [new Contact("c-vip-w43", "VIP Alice", ["vip-alice@example.test"], IsFavorite: true)],
            CancellationToken.None);
        await fixture.SeedMessageAsync(
            "acct-w43-prio", "msg-prio-1", "VIP Alice <vip-alice@example.test>",
            "Urgent VIP Signoff", "Need decision", isRead: false,
            dateUtc: DateTimeOffset.UtcNow.AddMinutes(10));

        await fixture.InitializeAndOpenMailAsync();
        var vm = fixture.ViewModel;

        // Subcase 1: Concurrent Quiet save during contact scan revokes native notification dispatch before factory entry.
        pauseNextContactScan = true;
        var scanTask = fixture.OnActorAsync(() => vm.CheckPriorityPersonNotificationsAsync(false, CancellationToken.None)).Unwrap();
        await contactScanPaused.Task.WaitAsync(DefaultTimeout);

        await fixture.Services.GetRequiredService<SenderPreferenceService>().SaveNotificationPreferenceAsync(
            "vip-alice@example.test", "VIP Alice", NotificationSenderPolicy.Quiet, "Quiet before native dispatch", CancellationToken.None);

        releaseContactScan.TrySetResult(true);
        await scanTask.WaitAsync(DefaultTimeout);
        Assert.Empty(fixture.SentNotifications);

        // Subcase 2: Clear Quiet, then simulate busy follow-up lease -> returns early WITHOUT baselining unseen candidate.
        await fixture.Services.GetRequiredService<SenderPreferenceService>().SaveNotificationPreferenceAsync(
            "vip-alice@example.test", "VIP Alice", NotificationSenderPolicy.AlwaysAlert, "Re-enabled", CancellationToken.None);
        await fixture.SeedMessageAsync(
            "acct-w43-prio", "msg-prio-2", "VIP Alice <vip-alice@example.test>",
            "Second VIP Alert", "Unread message", isRead: false,
            dateUtc: DateTimeOffset.UtcNow.AddMinutes(12));

        await fixture.OnActorAsync(() =>
        {
            IsPriorityDispatchingField.SetValue(vm, true);
            return true;
        });
        await (await fixture.OnActorAsync(() => vm.CheckPriorityPersonNotificationsAsync(false, CancellationToken.None)));
        Assert.Empty(fixture.SentNotifications);

        // Once busy flag clears, real priority check delivers the notification once (was not wrongly baselined while busy).
        await fixture.OnActorAsync(() =>
        {
            IsPriorityDispatchingField.SetValue(vm, false);
            return true;
        });
        await (await fixture.OnActorAsync(() => vm.CheckPriorityPersonNotificationsAsync(false, CancellationToken.None)));
        var delivered = Assert.Single(fixture.SentNotifications);
        Assert.Equal("priority-person-mail", delivered.ActionId);
        Assert.Contains("VIP Alice", delivered.Title, StringComparison.Ordinal);

        // Verify receipts & state persisted.
        var states = await fixture.Services.GetRequiredService<PriorityPersonNotificationStateStore>().ListAsync(CancellationToken.None);
        Assert.Contains(states, s => s.IsDelivered);
    }

    [Fact]
    public async Task Clear_chip_native_and_saved_search_ownership_rejects_nested_intent_and_preserves_neutral_retry_L1182()
    {
        var faultNextSearch = false;

        await using var fixture = await Wave43Cluster2Fixture.CreateAsync(
            onSearchAsync: (inner, query, page, ct) =>
            {
                if (faultNextSearch)
                {
                    faultNextSearch = false;
                    throw new InvalidOperationException("Simulated search store fault.");
                }

                return inner.SearchAsync(query, page, ct);
            },
            useLiveUiDispatcher: true);

        await fixture.SeedImapAccountAsync("acct-w43-srch");
        await fixture.SeedMessageAsync("acct-w43-srch", "msg-s1", "alice@example.test", "Quarterly Alpha", "Budget details", isRead: false);
        await fixture.SeedMessageAsync("acct-w43-srch", "msg-s2", "bob@example.test", "Weekly Beta", "Notes", isRead: false);
        await fixture.Services.GetRequiredService<SavedSearchStore>().SaveAsync(
            [new SavedSearchDefinition(
                "ss-missing-acct",
                "Scoped Missing",
                "Quarterly",
                string.Empty, string.Empty, string.Empty, string.Empty,
                null, null, null, null,
                false, false, false)
            {
                AccountScope = new SavedSearchAccountScope("acct-deleted", Guid.NewGuid().ToString("N"), "Deleted Work")
            }],
            CancellationToken.None);
        await fixture.InitializeAndOpenMailAsync(expectedMinimumMessages: 2);

        var vm = fixture.ViewModel;

        // Apply SearchText + AdvancedSearchFrom, verify RemoveSearchChip & ClearSearch obey nested intent guard.
        await fixture.OnActorAsync(() =>
        {
            vm.SearchText = "Quarterly";
            vm.AdvancedSearchFrom = "alice@example.test";
            Assert.Contains(vm.ActiveSearchChips, c => c.Key == "text");
            Assert.Contains(vm.ActiveSearchChips, c => c.Key == "from");
            return true;
        });

        await (await fixture.OnActorAsync(() => vm.RemoveSearchChipCommand.ExecuteAsync("from")));
        await fixture.WaitUntilOnActorAsync(
            () => vm.AdvancedSearchFrom == string.Empty && vm.SearchText == "Quarterly" && vm.MailLoading.IsReady,
            () => $"RemoveSearchChip failed: from='{vm.AdvancedSearchFrom}', text='{vm.SearchText}', loading={vm.MailLoading.State}:{vm.MailLoading.Detail}");

        // Nested newer SearchText edit during ClearSearchCommand PropertyChanging prevents old Clear from clobbering newer input.
        var injectedNewerText = false;
        Task clearTask = null!;
        await fixture.OnActorAsync(() =>
        {
            void InterceptSearchChanging(object? sender, PropertyChangingEventArgs e)
            {
                if (!injectedNewerText && e.PropertyName == nameof(MainWindowViewModel.SearchText))
                {
                    injectedNewerText = true;
                    vm.SearchText = "Beta";
                }
            }

            vm.PropertyChanging += InterceptSearchChanging;
            try
            {
                clearTask = vm.ClearSearchCommand.ExecuteAsync(null);
            }
            finally
            {
                vm.PropertyChanging -= InterceptSearchChanging;
            }
            return true;
        });

        await clearTask.WaitAsync(DefaultTimeout);
        await fixture.WaitUntilOnActorAsync(
            () => vm.SearchText == "Beta" && vm.MailLoading.IsReady,
            () => $"Nested Beta wait failed: text='{vm.SearchText}', loading={vm.MailLoading.State}:{vm.MailLoading.Detail}");
        Assert.True(injectedNewerText);

        // Clean ClearAdvancedSearchCommand clears all search filters cleanly.
        await (await fixture.OnActorAsync(() => vm.ClearAdvancedSearchCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(
            () => vm.SearchText == string.Empty && vm.MailLoading.IsReady,
            () => $"ClearAdvancedSearch failed: text='{vm.SearchText}', loading={vm.MailLoading.State}:{vm.MailLoading.Detail}");

        // Apply saved search scoped to an unavailable account holds without corrupting view.
        await fixture.WaitUntilOnActorAsync(
            () => vm.SavedSearches.Any(s => s.Id == "ss-missing-acct"),
            () => $"SavedSearches count={vm.SavedSearches.Count}");

        await fixture.OnActorAsync(() =>
        {
            vm.SelectedSavedSearch = Assert.Single(vm.SavedSearches, s => s.Id == "ss-missing-acct");
            return true;
        });
        await (await fixture.OnActorAsync(() => vm.ApplySelectedSavedSearchCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(
            () => vm.MailLoading.IsError,
            () => $"Expected missing-account error, loading={vm.MailLoading.State}:{vm.MailLoading.Detail}");
        Assert.Contains("Deleted Work", vm.MailLoading.Detail, StringComparison.Ordinal);

        // Recover cleanly via ClearAdvancedSearchCommand, then verify faulted SearchAsync path produces neutral retry status.
        await (await fixture.OnActorAsync(() => vm.ClearAdvancedSearchCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() => vm.MailLoading.IsReady);

        await fixture.OnActorAsync(() =>
        {
            vm.SearchText = "Quarterly";
            vm.AdvancedSearchFrom = "alice@example.test";
            return true;
        });
        faultNextSearch = true;
        await (await fixture.OnActorAsync(() => vm.RemoveSearchChipCommand.ExecuteAsync("from")));
        await fixture.WaitUntilOnActorAsync(
            () => vm.MailLoading.IsError &&
                  vm.MailLoading.Detail.Contains("Matching messages could not be confirmed", StringComparison.Ordinal),
            () => $"Expected neutral search retry status, loading={vm.MailLoading.State}:{vm.MailLoading.Detail}");
    }

    public interface IWave43Cluster2StoreProxy :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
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
        IProviderAccountWriterStore,
        IRuleOriginalContinuityCompositionWitness
    {
    }

    private class Cluster2StoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync;

        internal static IWave43Cluster2StoreProxy Wrap(
            ILocalMailStore inner,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync)
        {
            var proxy = Create<IWave43Cluster2StoreProxy, Cluster2StoreProxy>();
            var state = (Cluster2StoreProxy)(object)proxy;
            state.inner = inner;
            state.onSearchAsync = onSearchAsync;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMailQueryService.SearchAsync) &&
                onSearchAsync is not null &&
                args is [MailSearchQuery query, PageRequest page, CancellationToken ct])
            {
                return onSearchAsync((IMailQueryService)inner, query, page, ct);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }

    private class SecretProxy : DispatchProxy
    {
        private ISecretStore inner = null!;
        private Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onReadAsync;

        internal static ISecretStore Wrap(
            ISecretStore inner,
            Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onReadAsync)
        {
            var proxy = Create<ISecretStore, SecretProxy>();
            var state = (SecretProxy)(object)proxy;
            state.inner = inner;
            state.onReadAsync = onReadAsync;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ISecretStore.ReadAsync) &&
                onReadAsync is not null &&
                args is [string name, CancellationToken ct])
            {
                return onReadAsync(name, ct, token => inner.ReadAsync(name, token));
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }

    private class PlatformProxy : DispatchProxy
    {
        private IPlatformServices inner = null!;
        private ISecretStore secrets = null!;
        private ConcurrentQueue<NotificationRequest> sentNotifications = null!;

        internal static IPlatformServices Wrap(
            IPlatformServices inner,
            ISecretStore secrets,
            ConcurrentQueue<NotificationRequest> sentNotifications)
        {
            var proxy = Create<IPlatformServices, PlatformProxy>();
            var state = (PlatformProxy)(object)proxy;
            state.inner = inner;
            state.secrets = secrets;
            state.sentNotifications = sentNotifications;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == $"get_{nameof(IPlatformServices.SecretStore)}")
                return secrets;
            if (targetMethod.Name == nameof(IPlatformServices.ShowNotificationAsync) &&
                args is [NotificationRequest req, CancellationToken ct])
            {
                sentNotifications.Enqueue(req);
                return inner.ShowNotificationAsync(req, ct);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class Wave43Cluster2Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider basePlatformProvider;
        private readonly StatusPresentationHeadlessActor? actor;

        private Wave43Cluster2Fixture(
            string root,
            ServiceProvider basePlatformProvider,
            ServiceProvider services,
            StatusPresentationHeadlessActor? actor,
            SqliteLocalMailStore rawStore,
            IWave43Cluster2StoreProxy store,
            ConcurrentQueue<NotificationRequest> sentNotifications,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            this.basePlatformProvider = basePlatformProvider;
            Services = services;
            this.actor = actor;
            Store = rawStore;
            ProxyStore = store;
            SentNotifications = sentNotifications;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services { get; }
        internal SqliteLocalMailStore Store { get; }
        internal IWave43Cluster2StoreProxy ProxyStore { get; }
        internal ConcurrentQueue<NotificationRequest> SentNotifications { get; }
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task<Wave43Cluster2Fixture> CreateAsync(
            Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onSecretReadAsync = null,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync = null,
            bool useLiveUiDispatcher = false)
        {
            var root = Path.Combine(AppContext.BaseDirectory, ".w43-scratch", $"tapal-w43-c2-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = useLiveUiDispatcher ? null : new StatusPresentationHeadlessActor(pendingCapacity: 32);
            var sentNotifications = new ConcurrentQueue<NotificationRequest>();

            ServiceProvider basePlatformProvider;
            ServiceProvider services;
            IPlatformServices wrappedPlatform;
            SqliteLocalMailStore rawStore;
            IWave43Cluster2StoreProxy proxyStore;
            MainWindowViewModel vm;

            if (useLiveUiDispatcher)
            {
                basePlatformProvider = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.Build(root, liveUiPresentationActor: true));
                var basePlatform = basePlatformProvider.GetRequiredService<IPlatformServices>();
                var wrappedSecrets = SecretProxy.Wrap(basePlatform.SecretStore, onSecretReadAsync);
                wrappedPlatform = PlatformProxy.Wrap(basePlatform, wrappedSecrets, sentNotifications);
                services = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.Build(root, platformServices: wrappedPlatform, liveUiPresentationActor: true));
                rawStore = Assert.IsType<SqliteLocalMailStore>(services.GetRequiredService<ILocalMailStore>());
                await rawStore.InitializeAsync(CancellationToken.None);
                proxyStore = Cluster2StoreProxy.Wrap(rawStore, onSearchAsync);
                vm = await TestLiveUiDispatcher.InvokeAsync(() => CreateViewModel(services, wrappedPlatform, proxyStore));
            }
            else
            {
                basePlatformProvider = AppCompositionRoot.Build(root, headlessPresentationActor: actor!.Binding, mcpPresentationHost: actor);
                var basePlatform = basePlatformProvider.GetRequiredService<IPlatformServices>();
                var wrappedSecrets = SecretProxy.Wrap(basePlatform.SecretStore, onSecretReadAsync);
                wrappedPlatform = PlatformProxy.Wrap(basePlatform, wrappedSecrets, sentNotifications);
                services = AppCompositionRoot.Build(
                    root,
                    platformServices: wrappedPlatform,
                    headlessPresentationActor: actor.Binding,
                    mcpPresentationHost: actor);
                rawStore = Assert.IsType<SqliteLocalMailStore>(services.GetRequiredService<ILocalMailStore>());
                await rawStore.InitializeAsync(CancellationToken.None);
                proxyStore = Cluster2StoreProxy.Wrap(rawStore, onSearchAsync);
                vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, wrappedPlatform, proxyStore));
            }

            return new Wave43Cluster2Fixture(root, basePlatformProvider, services, actor, rawStore, proxyStore, sentNotifications, vm);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IPlatformServices platformServices,
            IWave43Cluster2StoreProxy mailStore) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                platformServices,
                mailStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                mailStore,
                mailStore,
                mailStore,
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
                mailStore,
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
                attachmentMemoryService: mailStore,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
                journalUnfinishedWorkService: services.GetService<JournalUnfinishedWorkService>(),
                taskUnfinishedWorkService: services.GetService<TaskUnfinishedWorkService>(),
                calendarUnfinishedWorkService: services.GetService<CalendarUnfinishedWorkService>(),
                applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
                settingsIdentityUnfinishedWorkService: services.GetService<SettingsIdentityUnfinishedWorkService>(),
                settingsSenderUnfinishedWorkService: services.GetService<SettingsSenderUnfinishedWorkService>(),
                undoSendWindowUnfinishedWorkService: services.GetService<UndoSendWindowUnfinishedWorkService>(),
                settingsNotificationUnfinishedWorkService: services.GetService<SettingsNotificationUnfinishedWorkService>(),
                mailReminderDefaultsUnfinishedWorkService: services.GetService<MailReminderDefaultsUnfinishedWorkService>(),
                mailRulesEditorUnfinishedWorkService: services.GetService<MailRulesEditorUnfinishedWorkService>(),
                composerTemplateMetadataUnfinishedWorkService: services.GetService<ComposerTemplateMetadataUnfinishedWorkService>(),
                accountSetupUnfinishedWorkService: services.GetService<AccountSetupUnfinishedWorkService>(),
                replyDeadlineUnfinishedWorkService: services.GetService<ReplyDeadlineUnfinishedWorkService>());

        internal async Task SeedImapAccountAsync(string accountId)
        {
            var email = $"{accountId}@example.test";
            var config = Services.GetRequiredService<AccountConfigurationStore>();
            var identities = Services.GetRequiredService<LocalIdentityStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var identity = new MailIdentity($"{accountId}:primary", accountId, email, accountId, null);
            var draft = new StoredImapSmtpAccount(accountId, accountId, email, "custom-imap-smtp", "imap.example.test", 993, MailTransportSecurity.SslTls,
                "smtp.example.test", 465, MailTransportSecurity.SslTls, MailAuthenticationKind.BasicPassword, email, $"secret-{accountId}", 100, true)
            {
                Identities = [identity],
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await config.SaveAsync(issued, CancellationToken.None, owner);
            await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
            await Store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true) { AccountIncarnationId = issued.AccountIncarnationId },
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
        }

        internal async Task SeedMessageAsync(
            string accountId,
            string messageId,
            string from,
            string subject,
            string body,
            bool isRead,
            DateTimeOffset? dateUtc = null)
        {
            var email = $"{accountId}@example.test";
            var summary = new MailMessageSummary(
                messageId, accountId, $"{accountId}-inbox", from, [email], [],
                subject, body, dateUtc ?? DateTimeOffset.UtcNow, isRead, false, false, null, $"18d00000{messageId.GetHashCode():x8}");
            await Store.UpsertMessageAsync(
                new MailMessage(summary, body, $"<p>{body}</p>", [], [], false),
                rawMimeStorageKey: null, CancellationToken.None);
        }

        internal async Task InitializeAndOpenMailAsync(int expectedMinimumMessages = 0)
        {
            await Services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            await (await OnActorAsync(() => ViewModel.InitializeAsync()));
            if (await OnActorAsync(() => ViewModel.IsFirstRunOnboardingActive))
                await (await OnActorAsync(() => ViewModel.SkipOnboardingCommand.ExecuteAsync(null)));
            await OnActorAsync(() => { ViewModel.OpenMailWorkspaceCommand.Execute(null); return true; });
            await WaitUntilOnActorAsync(
                () => ViewModel.HasRealAccounts && ViewModel.MailLoading.IsReady && ViewModel.Messages.Count >= expectedMinimumMessages,
                () => $"Init failed: hasReal={ViewModel.HasRealAccounts}, loading={ViewModel.MailLoading.State}:{ViewModel.MailLoading.Detail}, msgs={ViewModel.Messages.Count}, folders={ViewModel.Folders.Count}");
        }

        internal Task<T> OnActorAsync<T>(Func<T> action) =>
            actor is null ? TestLiveUiDispatcher.InvokeAsync(action) : ExecuteOnActorAsync(actor, action);

        internal async Task WaitUntilOnActorAsync(Func<bool> condition, Func<string>? describeState = null)
        {
            for (var i = 0; i < 400; i++)
            {
                if (await OnActorAsync(condition)) return;
                await Task.Delay(25);
            }
            var satisfied = await OnActorAsync(condition);
            if (!satisfied && describeState is not null)
            {
                var info = await OnActorAsync(describeState);
                Assert.Fail($"WaitUntilOnActorAsync timed out: {info}");
            }
            Assert.True(satisfied);
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception error) { tcs.SetException(error); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}.");
            await submission.Receipt.Settlement;
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            await (await OnActorAsync(() => ViewModel.DisposeAsync().AsTask()));
            if (actor is not null)
            {
                await actor.CloseAdmission();
                await actor.Completion;
            }
            await Services.DisposeAsync();
            await basePlatformProvider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
