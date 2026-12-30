// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave47UiSequential", DisableParallelization = true)]
public sealed class TapalWave47UiSequentialCollection;

[Collection("TapalWave47UiSequential")]
public sealed class Wave47LifecycleHoldCleaningAndCmp002UiTests
{
    static Wave47LifecycleHoldCleaningAndCmp002UiTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1206 (A2-J1): CloseMailContentOwnershipAsync closes refresh admission cleanly, joins
    // active refresh producers via cancellation without deadlocking synchronous Dispose() on UI actor,
    // rejects post-close RefreshCommand admission, and settles DisposeAsync with native bridge parity.
    [Fact]
    public async Task A2_j1_closure_closes_refresh_admission_joins_active_producers_and_sync_dispose_does_not_deadlock_L1206()
    {
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextRefresh = false;

        await using var fixture = await Wave47UiFixture.CreateAsync(
            onReadMailWindowAsync: async (inner, request, ct) =>
            {
                if (pauseNextRefresh)
                {
                    pauseNextRefresh = false;
                    refreshEntered.TrySetResult();
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var reg = ct.Register(() => cancelled.TrySetResult());
                    await cancelled.Task.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                return await inner.ReadMailWindowAsync(request, ct).ConfigureAwait(false);
            });

        await fixture.SeedAccountAsync("acct-w47-j1", includeArchive: false, includeTrash: false);
        await fixture.SeedMessageAsync(
            "acct-w47-j1",
            "msg-w47-j1-1",
            "peer@example.test",
            "A2-J1 Subject",
            "Body for A2-J1 refresh closure.",
            DateTimeOffset.UtcNow);
        await fixture.OpenMailWorkspaceAndWaitReadyAsync();

        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady,
            "Initial A2-J1 mailbox load did not settle.");

        var acctJ1 = await fixture.InvokeOnDispatcherAsync(() =>
            Assert.Single(vm.Accounts, a => !a.IsUnified && a.Id == "acct-w47-j1"));
        await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctJ1);
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedAccount?.Id == "acct-w47-j1" && vm.SelectedFolder?.Id == "acct-w47-j1-inbox" && vm.Messages.Count == 1,
            "Concrete A2-J1 account folder load did not settle.");

        pauseNextRefresh = true;
        Task refreshTask = null!;
        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            refreshTask = vm.RefreshCommand.ExecuteAsync(null);
        });
        await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Synchronous Dispose() on live UI dispatcher must settle without deadlocking the actor.
        var disposeCompleted = await fixture.InvokeOnDispatcherAsync(() =>
        {
            vm.Dispose();
            return true;
        }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(disposeCompleted);

        try
        {
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
        }

        // Post-close RefreshCommand admission must be rejected without calling store query again.
        var listCallsBeforePostClose = fixture.Proxy?.ListMessagesCallCount ?? 0;
        var windowCallsBeforePostClose = fixture.Proxy?.ReadMailWindowCallCount ?? 0;
        Assert.True(windowCallsBeforePostClose >= 1);
        await fixture.RunOnDispatcherAsync(() => vm.RefreshCommand.ExecuteAsync(null));
        Assert.Equal(listCallsBeforePostClose, fixture.Proxy?.ListMessagesCallCount ?? 0);
        Assert.Equal(windowCallsBeforePostClose, fixture.Proxy?.ReadMailWindowCallCount ?? 0);

        await fixture.RunOnDispatcherAsync(() => vm.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await fixture.InvokeOnDispatcherAsync(() => vm.IsNativeManagedBridgeDisposalSucceeded));
    }

    // Requirement L1293 (Stage C): ReserveMailContentHoldBeforeContextNotification holds pre-notification
    // list state cleanly before PropertyChanging fires; a throwing PropertyChanging observer propagates
    // unchanged without mutating SelectedAccount/SelectedFolder and triggers exact-revision recovery.
    [Fact]
    public async Task Stage_c_atomic_hold_recovers_exact_revision_after_throwing_property_changing_L1293()
    {
        await using var fixture = await Wave47UiFixture.CreateAsync();
        await fixture.SeedAccountAsync("acct-a", includeArchive: true, includeTrash: false);
        await fixture.SeedAccountAsync("acct-b", includeArchive: false, includeTrash: false);
        await fixture.SeedMessageAsync(
            "acct-a",
            "msg-w47-a1",
            "alpha@example.test",
            "Account A Message",
            "Body in account A inbox.",
            DateTimeOffset.UtcNow);
        await fixture.SeedMessageAsync(
            "acct-b",
            "msg-w47-b1",
            "beta@example.test",
            "Account B Message",
            "Body in account B inbox.",
            DateTimeOffset.UtcNow);

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady && vm.Messages.Count > 0,
            "Expected initial mail rows to load before Stage C test.");

        var (acctA, acctB) = await fixture.InvokeOnDispatcherAsync(() => (
            Assert.Single(vm.Accounts, a => !a.IsUnified && a.Id == "acct-a"),
            Assert.Single(vm.Accounts, a => !a.IsUnified && a.Id == "acct-b")));

        await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctA);
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedAccount?.Id == "acct-a" && vm.Messages.Any(m => m.Id == "msg-w47-a1"),
            "Account A failed to settle.");

        var throwOnAccountChanging = true;
        int? messagesCountDuringAccountChanging = null;
        object? visibleSelectedDuringAccountChanging = "uninitialized";
        PropertyChangingEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedAccount) && throwOnAccountChanging)
            {
                messagesCountDuringAccountChanging = vm.Messages.Count;
                visibleSelectedDuringAccountChanging = vm.VisibleSelectedMessage;
                throw new InvalidOperationException("Simulated Stage C SelectedAccount PropertyChanging fault.");
            }
        };

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.PropertyChanging += handler;
            try
            {
                var ex = Assert.Throws<InvalidOperationException>(() => vm.SelectedAccount = acctB);
                Assert.Equal("Simulated Stage C SelectedAccount PropertyChanging fault.", ex.Message);
            }
            finally
            {
                throwOnAccountChanging = false;
                vm.PropertyChanging -= handler;
            }
        });

        Assert.Equal(0, messagesCountDuringAccountChanging);
        Assert.Null(visibleSelectedDuringAccountChanging);
        Assert.Equal("acct-a", await fixture.InvokeOnDispatcherAsync(() => vm.SelectedAccount?.Id));

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedAccount?.Id == "acct-a" && vm.Messages.Any(m => m.Id == "msg-w47-a1"),
            "Exact-revision Stage C recovery did not restore Account A mail rows.");

        // Repeat Stage C throwing PropertyChanging fault on SelectedFolder.
        var (inboxA, archiveA) = await fixture.InvokeOnDispatcherAsync(() => (
            Assert.Single(vm.Folders, f => f.Id == "acct-a-inbox"),
            Assert.Single(vm.Folders, f => f.Id == "acct-a-archive")));
        Assert.Equal(inboxA.Id, await fixture.InvokeOnDispatcherAsync(() => vm.SelectedFolder?.Id));

        var throwOnFolderChanging = true;
        int? messagesCountDuringFolderChanging = null;
        object? visibleSelectedDuringFolderChanging = "uninitialized";
        PropertyChangingEventHandler folderHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedFolder) && throwOnFolderChanging)
            {
                messagesCountDuringFolderChanging = vm.Messages.Count;
                visibleSelectedDuringFolderChanging = vm.VisibleSelectedMessage;
                throw new InvalidOperationException("Simulated Stage C SelectedFolder PropertyChanging fault.");
            }
        };

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.PropertyChanging += folderHandler;
            try
            {
                var ex = Assert.Throws<InvalidOperationException>(() => vm.SelectedFolder = archiveA);
                Assert.Equal("Simulated Stage C SelectedFolder PropertyChanging fault.", ex.Message);
            }
            finally
            {
                throwOnFolderChanging = false;
                vm.PropertyChanging -= folderHandler;
            }
        });

        Assert.Equal(0, messagesCountDuringFolderChanging);
        Assert.Null(visibleSelectedDuringFolderChanging);
        Assert.Equal("acct-a-inbox", await fixture.InvokeOnDispatcherAsync(() => vm.SelectedFolder?.Id));

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedFolder?.Id == "acct-a-inbox" && vm.Messages.Any(m => m.Id == "msg-w47-a1"),
            "Exact-revision Stage C recovery did not restore Inbox A mail rows.");
    }

    // Requirement L1330: Non-exact-move Cleaning actions (mark-read, archive) admit active intents before
    // mutating messages, finalize persisted history cleanly, and hold when an overlapping intent is active.
    [Fact]
    public async Task Cleaning_non_exact_move_actions_admit_active_intent_finalize_and_hold_overlapping_scope_L1330()
    {
        await using var fixture = await Wave47UiFixture.CreateAsync();
        await fixture.SeedAccountAsync("acct-w47-clean", includeArchive: true, includeTrash: true);

        const string listHeaders =
            "List-ID: <weekly-brief.example.com>\r\n" +
            "Precedence: bulk\r\n" +
            "List-Unsubscribe: <https://unsub.example.com/1>\r\n" +
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n";
        await fixture.SeedMessageAsync(
            "acct-w47-clean",
            "msg-w47-c1",
            "digest@weekly-brief.example.com",
            "Weekly engineering digest #1",
            "Roundup content 1.",
            DateTimeOffset.UtcNow.AddDays(-2),
            isRead: false,
            extraHeaders: listHeaders);
        await fixture.SeedMessageAsync(
            "acct-w47-clean",
            "msg-w47-c2",
            "digest@weekly-brief.example.com",
            "Weekly engineering digest #2",
            "Roundup content 2.",
            DateTimeOffset.UtcNow.AddDays(-3),
            isRead: false,
            extraHeaders: listHeaders);

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady,
            "Cleaning test failed initial mail load.");

        await fixture.RunOnDispatcherAsync(async () =>
        {
            vm.OpenCleaningWorkspaceCommand.Execute(null);
            await vm.RefreshCleaningAssistantCommand.ExecuteAsync(null);
        });

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.CleaningGroups.Any(g => g.Title == "List: weekly-brief.example.com"),
            "Expected weekly-brief Cleaning group to be scanned.");

        await fixture.RunOnDispatcherAsync(async () =>
        {
            var group = Assert.Single(vm.CleaningGroups, g => g.Title == "List: weekly-brief.example.com");
            vm.SelectedCleaningGroup = group;
            var markRead = Assert.Single(vm.CleaningActionOptions, o => o.ActionKey == "mark-read");
            vm.SelectedCleaningAction = markRead;
            await vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
            if (vm.IsCleaningActionConfirmationOpen)
            {
                await vm.ConfirmCleaningGroupActionCommand.ExecuteAsync(null);
            }
        });

        var batchStore = fixture.Services.GetRequiredService<CleaningOperationBatchStore>();
        var recentAfterMarkRead = await batchStore.ListRecentAsync(CancellationToken.None);
        Assert.NotEmpty(recentAfterMarkRead);
        Assert.Contains(recentAfterMarkRead, batch => batch.ActionKey == "mark-read" && batch.CompletedCount == 2);
        Assert.Empty(await batchStore.ListActiveIntentsAsync(CancellationToken.None));

        // Pre-admit an overlapping active intent for Archive -> executing Archive must fail closed and hold.
        var conflictingIntentId = Guid.NewGuid().ToString("N");
        await batchStore.AdmitNewAsync(
            new CleaningOperationBatchActiveIntent(
                Id: conflictingIntentId,
                AdmittedAtUtc: DateTimeOffset.UtcNow,
                GroupId: "group-conflict",
                GroupTitle: "List: weekly-brief.example.com",
                ActionKey: "archive",
                ActionLabel: "Archive",
                Items:
                [
                    new CleaningOperationBatchIntentItem(
                        "acct-w47-clean",
                        "msg-w47-c1",
                        nameof(MessageOperationKind.Archive),
                        null,
                        null,
                        null,
                        null)
                ],
                SenderAddresses: []),
            CancellationToken.None);

        await fixture.RunOnDispatcherAsync(async () =>
        {
            var group = Assert.Single(vm.CleaningGroups, g => g.Title == "List: weekly-brief.example.com");
            vm.SelectedCleaningGroup = group;
            var archiveAction = Assert.Single(vm.CleaningActionOptions, o => o.ActionKey == "archive");
            vm.SelectedCleaningAction = archiveAction;
            await vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
            if (vm.IsCleaningActionConfirmationOpen)
            {
                await vm.ConfirmCleaningGroupActionCommand.ExecuteAsync(null);
            }
        });

        Assert.Equal("Cleaning action held", await fixture.InvokeOnDispatcherAsync(() => vm.StatusText));
        var store = fixture.Services.GetRequiredService<ILocalMailStore>();
        Assert.Equal("acct-w47-clean-inbox", (await store.ReadMessageAsync("msg-w47-c1", CancellationToken.None))?.Summary.FolderId);
        Assert.Equal("acct-w47-clean-inbox", (await store.ReadMessageAsync("msg-w47-c2", CancellationToken.None))?.Summary.FolderId);
    }

    // Requirement L2051: Selected-original EML UI export serializes publication under OwnerOnlyFileWriter,
    // writes 0600 exact MIME bytes, supports Review/Acknowledge, and on cancellation leaves no new file with Held outcome.
    [Fact]
    public async Task Selected_original_eml_ui_export_serializes_commit_and_retains_truthful_outcome_L2051()
    {
        var pauseSecondStream = false;
        var secondStreamEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var fixture = await Wave47UiFixture.CreateAsync(
            onStreamOriginalRawMimeAsync: async (inner, source, witness, destination, ct) =>
            {
                if (pauseSecondStream)
                {
                    pauseSecondStream = false;
                    secondStreamEntered.TrySetResult();
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var reg = ct.Register(() => cancelled.TrySetResult());
                    await cancelled.Task.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                return await inner.StreamOriginalSelectedRawMimeAsync(source, witness, destination, ct).ConfigureAwait(false);
            });

        await fixture.SeedAccountAsync("acct-w47-eml", includeArchive: false, includeTrash: false);
        var rawMimeText = await fixture.SeedMessageAsync(
            "acct-w47-eml",
            "msg-w47-eml-1",
            "origin@example.test",
            "EML UI Custody Subject",
            "Original EML body content.",
            DateTimeOffset.UtcNow);

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady && vm.Messages.Any(m => m.Id == "msg-w47-eml-1"),
            "EML test initial mail load failed.");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-w47-eml-1");
        });

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady &&
                  vm.VisibleSelectedMessage?.Id == "msg-w47-eml-1" &&
                  vm.SelectedMessageDetail.MessageId == "msg-w47-eml-1" &&
                  vm.SelectedMessageDetail.HasUsableProjection &&
                  !string.IsNullOrWhiteSpace(vm.SelectedMessageDetail.RawPointerWitness),
            "Selected message reader lease did not settle before EML export.");

        await fixture.RunOnDispatcherAsync(() => vm.ExportSelectedMessageEmlCommand.ExecuteAsync(null));

        var exportsDir = Path.Combine(fixture.Platform.Paths.DataDirectory, "exports", "messages");
        var emlFiles = Directory.GetFiles(exportsDir, "*.eml");
        var exportedEml = Assert.Single(emlFiles);
        Assert.Equal(Encoding.UTF8.GetBytes(rawMimeText), await File.ReadAllBytesAsync(exportedEml));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(exportedEml));
        }
        Assert.Empty(Directory.GetFiles(exportsDir, "*.tmp", SearchOption.AllDirectories));

        Assert.True(await fixture.InvokeOnDispatcherAsync(() => vm.HasUnacknowledgedSelectedMessageActionOutcomes));
        var savedDetails = await fixture.InvokeOnDispatcherAsync(() => vm.SelectedMessageActionOutcomeDetails);
        Assert.Contains("The private export was saved.", savedDetails, StringComparison.Ordinal);

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.ReviewSelectedMessageActionOutcomesCommand.Execute(null);
            vm.AcknowledgeSelectedMessageActionOutcomeCommand.Execute(null);
        });
        Assert.False(await fixture.InvokeOnDispatcherAsync(() => vm.HasUnacknowledgedSelectedMessageActionOutcomes));

        // Canceled second export must leave zero new .eml or .tmp files and retain Held outcome without ExportPath.
        pauseSecondStream = true;
        Task canceledExportTask = null!;
        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            canceledExportTask = vm.ExportSelectedMessageEmlCommand.ExecuteAsync(null);
        });
        await secondStreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.RunOnDispatcherSyncAsync(() => vm.ExportSelectedMessageEmlCommand.Cancel());
        await canceledExportTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(Directory.GetFiles(exportsDir, "*.eml"));
        Assert.Empty(Directory.GetFiles(exportsDir, "*.tmp", SearchOption.AllDirectories));
        Assert.True(await fixture.InvokeOnDispatcherAsync(() => vm.HasUnacknowledgedSelectedMessageActionOutcomes));
        var heldDetails = await fixture.InvokeOnDispatcherAsync(() => vm.SelectedMessageActionOutcomeDetails);
        Assert.Contains("The original source was held before a public export started.", heldDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("A private export candidate is retained for this result.", heldDetails, StringComparison.Ordinal);
    }

    // Requirement L3316 (CMP-002): Pre-Starting source capture, synchronous mode save refusal inside
    // MailListTransitionStarting, durable per-account Focus save & Reset readback, and All Mail Return recovery.
    [Fact]
    public async Task Cmp002_control_query_ownership_sync_starting_refusal_durable_save_reset_and_return_restore_L3316()
    {
        await using var fixture = await Wave47UiFixture.CreateAsync();
        await fixture.SeedAccountAsync("acct-w47-cmp", includeArchive: true, includeTrash: false);
        await fixture.SeedMessageAsync(
            "acct-w47-cmp",
            "msg-w47-cmp-1",
            "sender@example.test",
            "Quarterly planning update",
            "Quarterly-filter body content.",
            DateTimeOffset.UtcNow);

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady,
            "CMP-002 initial mail state did not settle.");

        var acctCmp = await fixture.InvokeOnDispatcherAsync(() =>
            Assert.Single(vm.Accounts, a => !a.IsUnified && a.Id == "acct-w47-cmp"));
        await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctCmp);
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady &&
                  vm.SelectedAccount?.Id == "acct-w47-cmp" &&
                  vm.SelectedFolder?.Id == "acct-w47-cmp-inbox" &&
                  vm.IsInboxModeAvailable &&
                  vm.CanOpenAllMailScope,
            "CMP-002 concrete account Inbox state did not settle.");

        // 1. Durable per-account Focus save and Reset readback across fresh InboxModePreferenceService.
        await fixture.RunOnDispatcherAsync(() => vm.SetInboxModeCommand.ExecuteAsync("Focus"));
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.IsFocusInboxMode && vm.MailLoading.IsReady,
            "Expected Focus inbox mode after durable save.");

        var prefProbe = new InboxModePreferenceService(fixture.Platform);
        var (docAfterFocus, _) = await prefProbe.LoadWithStatusAsync(CancellationToken.None);
        Assert.Equal(InboxPresentationMode.Focus, InboxModePreferenceService.ModeFor(docAfterFocus, "acct-w47-cmp"));

        // Healthy state ResetInboxModesCommand is a safe no-op preserving Focus and list interaction.
        await fixture.RunOnDispatcherAsync(() => vm.ResetInboxModesCommand.ExecuteAsync(null));
        Assert.True(await fixture.InvokeOnDispatcherAsync(() => vm.IsFocusInboxMode && vm.IsMailListInteractionEnabled));
        var (docAfterHealthyReset, _) = await prefProbe.LoadWithStatusAsync(CancellationToken.None);
        Assert.Equal(InboxPresentationMode.Focus, InboxModePreferenceService.ModeFor(docAfterHealthyReset, "acct-w47-cmp"));

        await fixture.RunOnDispatcherAsync(() => vm.SetInboxModeCommand.ExecuteAsync("Classic"));
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.IsClassicInboxMode && vm.MailLoading.IsReady,
            "Expected Classic inbox mode after explicit switch back to Classic.");

        var (docAfterClassicSave, _) = await prefProbe.LoadWithStatusAsync(CancellationToken.None);
        Assert.Equal(InboxPresentationMode.Classic, InboxModePreferenceService.ModeFor(docAfterClassicSave, "acct-w47-cmp"));

        // 2. Synchronous mode save invoked inside MailListTransitionStarting must be refused without mutating state.
        var startingObserved = false;
        var modeInsideStartingAfterSyncCall = InboxPresentationMode.Focus;
        long startingTransitionId = 0;
        long startingCapturedSearchIntent = 0;
        string? startingCapturedAccountId = null;
        string? startingCapturedFolderId = null;
        EventHandler<MailListTransitionEventArgs> startingHandler = (_, args) =>
        {
            if (startingObserved) return;
            startingObserved = true;
            startingTransitionId = args.TransitionId;
            startingCapturedAccountId = args.Source.AccountId;
            startingCapturedFolderId = args.Source.FolderId;
            startingCapturedSearchIntent = args.Source.Controls.SearchIntent;
            vm.SetInboxModeCommand.Execute("Focus");
            modeInsideStartingAfterSyncCall = vm.CurrentInboxMode;
        };

        await fixture.RunOnDispatcherAsync(async () =>
        {
            vm.MailListTransitionStarting += startingHandler;
            try
            {
                vm.SearchText = "quarterly-filter";
                await vm.ShowAllMailCommand.ExecuteAsync(null);
            }
            finally
            {
                vm.MailListTransitionStarting -= startingHandler;
            }
        });

        Assert.True(startingObserved);
        Assert.True(startingTransitionId > 0);
        Assert.True(startingCapturedSearchIntent > 0);
        Assert.Equal("acct-w47-cmp", startingCapturedAccountId);
        Assert.Equal("acct-w47-cmp-inbox", startingCapturedFolderId);
        Assert.Equal(InboxPresentationMode.Classic, modeInsideStartingAfterSyncCall);
        Assert.Equal(InboxPresentationMode.Classic, await fixture.InvokeOnDispatcherAsync(() => vm.CurrentInboxMode));

        var (docAfterRefusedSyncSave, _) = await prefProbe.LoadWithStatusAsync(CancellationToken.None);
        Assert.Equal(InboxPresentationMode.Classic, InboxModePreferenceService.ModeFor(docAfterRefusedSyncSave, "acct-w47-cmp"));

        // 3. All Mail Return must restore prior Inbox folder and SearchText cleanly.
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.IsAllMailScopeSelected && vm.CanRestorePreviousMailView,
            "All Mail scope did not become ready for Return test.");

        await fixture.RunOnDispatcherAsync(() => vm.RestorePreviousMailViewCommand.ExecuteAsync(null));
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && !vm.IsAllMailScopeSelected && vm.SelectedFolder?.Id == "acct-w47-cmp-inbox",
            "RestorePreviousMailViewCommand did not restore previous Inbox scope.");

        Assert.Equal("quarterly-filter", await fixture.InvokeOnDispatcherAsync(() => vm.SearchText));
        Assert.Equal("acct-w47-cmp-inbox", await fixture.InvokeOnDispatcherAsync(() => vm.SelectedFolder?.Id));

        // 4. Direct durable Save and Reset receipt settlement via InboxModePreferenceService.
        var saveReceipt = await prefProbe.AdmitSave("acct-w47-cmp", InboxPresentationMode.Focus).CommitAsync();
        Assert.Equal(InboxModeCommitStatus.Committed, saveReceipt.Status);
        var resetReceipt = await prefProbe.AdmitReset().CommitAsync();
        Assert.Equal(InboxModeCommitStatus.Committed, resetReceipt.Status);
        var freshProbe = new InboxModePreferenceService(fixture.Platform);
        var (docAfterServiceReset, _) = await freshProbe.LoadWithStatusAsync(CancellationToken.None);
        Assert.Equal(InboxPresentationMode.Classic, InboxModePreferenceService.ModeFor(docAfterServiceReset, "acct-w47-cmp"));
    }

    private sealed class InstantSyncCoordinator : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new Dictionary<string, SyncHealth>(StringComparer.Ordinal);

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(
                SyncHealthState.Ready,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null,
                null));

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult(AccountHealth);

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    public interface IWave47QueryProxy :
        IMailQueryService,
        IMailQueryWindowService,
        IMailSourceLifetimeVerificationService,
        IAccountSpecialFolderPolicyStore
    {
    }

    private sealed class Wave47UiFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private int disposed;

        private Wave47UiFixture(
            string root,
            IPlatformServices platform,
            ServiceProvider services,
            QueryInterceptorProxy? proxy,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            Platform = platform;
            this.services = services;
            Proxy = proxy;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services => services;
        internal IPlatformServices Platform { get; }
        internal QueryInterceptorProxy? Proxy { get; }
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task<Wave47UiFixture> CreateAsync(
            Func<IMailQueryService, string, string, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListMessagesAsync = null,
            Func<IMailQueryService, SelectedOriginalMessageSource, string, Stream, CancellationToken, Task<SelectedOriginalRawMimeStreamResult>>? onStreamOriginalRawMimeAsync = null,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindowAsync = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = Path.Combine(
                AppContext.BaseDirectory,
                ".w47-scratch",
                $"tapal-w47-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);

            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);

            QueryInterceptorProxy? proxyState = null;
            MainWindowViewModel vm;
            if (onListMessagesAsync is not null || onReadMailWindowAsync is not null || onStreamOriginalRawMimeAsync is not null)
            {
                var proxy = QueryInterceptorProxy.Wrap(
                    innerStore,
                    onListMessagesAsync,
                    onReadMailWindowAsync,
                    onStreamOriginalRawMimeAsync,
                    out proxyState);
                vm = await TestLiveUiDispatcher.InvokeAsync(() =>
                    (onListMessagesAsync is not null || onReadMailWindowAsync is not null)
                        ? ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                            services,
                            (IMailQueryService)proxy,
                            (IBackgroundSyncCoordinator)new InstantSyncCoordinator())
                        : ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                            services,
                            (IMailQueryService)proxy));
            }
            else
            {
                vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            }

            return new Wave47UiFixture(root, platform, services, proxyState, vm);
        }

        internal async Task SeedAccountAsync(string accountId, bool includeArchive, bool includeTrash)
        {
            var email = $"{accountId}@example.test";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var identities = services.GetRequiredService<LocalIdentityStore>();
            var store = services.GetRequiredService<ILocalMailStore>();

            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var identity = new MailIdentity($"{accountId}:primary", accountId, email, accountId, null);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: accountId,
                EmailAddress: email,
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.test",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.test",
                SmtpPort: 465,
                SmtpSecurity: MailTransportSecurity.SslTls,
                AuthenticationKind: MailAuthenticationKind.BasicPassword,
                CredentialUserName: email,
                SecretName: $"secret-{accountId}",
                MaxMessagesPerFolder: 100,
                DownloadBodies: true)
            {
                Identities = [identity],
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };

            using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await config.SaveAsync(issued, CancellationToken.None, owner);
            await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);

            var folders = new List<MailFolder>
            {
                new($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
            };
            if (includeArchive)
            {
                folders.Add(new MailFolder($"{accountId}-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0));
            }
            if (includeTrash)
            {
                folders.Add(new MailFolder($"{accountId}-trash", issued.AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0));
            }
            await store.UpsertFoldersAsync(folders, CancellationToken.None);
        }

        internal async Task<string> SeedMessageAsync(
            string accountId,
            string messageId,
            string from,
            string subject,
            string body,
            DateTimeOffset date,
            bool isRead = false,
            string extraHeaders = "")
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var folderId = $"{accountId}-inbox";
            var summary = new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: folderId,
                From: from,
                To: [$"{accountId}@example.test"],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: date,
                IsRead: isRead,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: $"thread-{messageId}",
                ProviderMessageId: $"pid-{messageId}");

            await store.UpsertMessageAsync(
                new MailMessage(
                    summary,
                    body,
                    $"<p>{body}</p>",
                    [new MimePart("text/plain", null, Encoding.UTF8.GetByteCount(body), $"parts/{messageId}.txt")],
                    [],
                    IsBodyTruncated: false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            var rawMime = $"From: {from}\r\nTo: {accountId}@example.test\r\nSubject: {subject}\r\n{extraHeaders}\r\n{body}\r\n";
            await store.SaveRawMimeAsync(messageId, new MemoryStream(Encoding.UTF8.GetBytes(rawMime)), CancellationToken.None);
            return rawMime;
        }

        internal async Task OpenMailWorkspaceAndWaitReadyAsync()
        {
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            await RunOnDispatcherAsync(async () =>
            {
                await ViewModel.InitializeAsync();
                if (ViewModel.IsFirstRunOnboardingActive)
                {
                    await ViewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }

                ViewModel.OpenMailWorkspaceCommand.Execute(null);
            });
        }

        internal Task RunOnDispatcherSyncAsync(Action action) =>
            TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });

        internal Task<T> InvokeOnDispatcherAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);

        internal Task RunOnDispatcherAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        internal async Task WaitUntilOnDispatcherAsync(Func<bool> predicate, string failureMessage, int timeoutSeconds = 10)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (await InvokeOnDispatcherAsync(predicate))
                {
                    return;
                }

                await Task.Delay(25);
            }

            Assert.True(await InvokeOnDispatcherAsync(predicate), failureMessage);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await RunOnDispatcherAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
                SqliteConnection.ClearAllPools();
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, recursive: true);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal class QueryInterceptorProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailQueryService, string, string, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListMessagesAsync;
        private Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindowAsync;
        private Func<IMailQueryService, SelectedOriginalMessageSource, string, Stream, CancellationToken, Task<SelectedOriginalRawMimeStreamResult>>? onStreamOriginalRawMimeAsync;

        internal int ListMessagesCallCount { get; private set; }
        internal int ReadMailWindowCallCount { get; private set; }

        internal static IWave47QueryProxy Wrap(
            ILocalMailStore inner,
            Func<IMailQueryService, string, string, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListMessagesAsync,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindowAsync,
            Func<IMailQueryService, SelectedOriginalMessageSource, string, Stream, CancellationToken, Task<SelectedOriginalRawMimeStreamResult>>? onStreamOriginalRawMimeAsync,
            out QueryInterceptorProxy state)
        {
            var proxy = Create<IWave47QueryProxy, QueryInterceptorProxy>();
            state = (QueryInterceptorProxy)(object)proxy;
            state.inner = inner;
            state.onListMessagesAsync = onListMessagesAsync;
            state.onReadMailWindowAsync = onReadMailWindowAsync;
            state.onStreamOriginalRawMimeAsync = onStreamOriginalRawMimeAsync;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            if (targetMethod.Name == nameof(IMailQueryService.ListMessagesAsync) &&
                args is [string accountId, string folderId, PageRequest page, CancellationToken ct])
            {
                ListMessagesCallCount++;
                if (onListMessagesAsync is not null)
                {
                    return onListMessagesAsync(inner, accountId, folderId, page, ct);
                }
            }

            if (targetMethod.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync) &&
                args is [MailQueryWindowRequest request, CancellationToken windowCt])
            {
                ReadMailWindowCallCount++;
                if (onReadMailWindowAsync is not null)
                {
                    return onReadMailWindowAsync((IMailQueryWindowService)inner, request, windowCt);
                }
            }

            if (targetMethod.Name == nameof(IMailQueryService.StreamOriginalSelectedRawMimeAsync) &&
                onStreamOriginalRawMimeAsync is not null &&
                args is [SelectedOriginalMessageSource source, string witness, Stream destination, CancellationToken streamCt])
            {
                return onStreamOriginalRawMimeAsync(inner, source, witness, destination, streamCt);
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
}
