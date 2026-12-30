// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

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

public sealed class Wave43MailReaderFoldersAndAllMailTests
{
    private const string ReminderSecretName = "tapal.mail-reminders.key.v1";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly FieldInfo VerifiedMailReaderReceiptField =
        typeof(MainWindowViewModel).GetField("verifiedMailReaderReceipt", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "verifiedMailReaderReceipt");

    private static readonly MethodInfo CaptureMailReaderAdmissionWitnessMethod =
        typeof(MainWindowViewModel).GetMethod("CaptureMailReaderAdmissionWitness", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, "CaptureMailReaderAdmissionWitness");

    private static readonly MethodInfo ReadSelectedMessageAsyncMethod =
        typeof(MainWindowViewModel).GetMethod("ReadSelectedMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, "ReadSelectedMessageAsync");

    private static readonly MethodInfo QueueHistoricalMailOwnershipRefreshMethod =
        typeof(MainWindowViewModel).GetMethod("QueueHistoricalMailOwnershipRefresh", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, "QueueHistoricalMailOwnershipRefresh");

    private static readonly MethodInfo TryPublishFolderProjectionMethod =
        typeof(MainWindowViewModel).GetMethod("TryPublishFolderProjection", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, "TryPublishFolderProjection");

    private static readonly MethodInfo CaptureFolderProjectionTicketMethod =
        typeof(MainWindowViewModel).GetMethod("CaptureFolderProjectionTicket", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, "CaptureFolderProjectionTicket");

    private static readonly FieldInfo FolderLoadGenerationField =
        typeof(MainWindowViewModel).GetField("folderLoadGeneration", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "folderLoadGeneration");

    private static readonly FieldInfo HistoricalOwnershipCurrentField =
        typeof(MainWindowViewModel).GetField("historicalOwnershipCurrent", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "historicalOwnershipCurrent");

    private static readonly FieldInfo IsAllMailReturnPendingField =
        typeof(MainWindowViewModel).GetField("isAllMailReturnPending", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "isAllMailReturnPending");

    private static readonly PropertyInfo HasVerifiedMailContentPresentationProperty =
        typeof(MainWindowViewModel).GetProperty("HasVerifiedMailContentPresentation", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMemberException(typeof(MainWindowViewModel).FullName, "HasVerifiedMailContentPresentation");

    private static bool IsVerifiedContentPresented(MainWindowViewModel vm) =>
        (bool)HasVerifiedMailContentPresentationProperty.GetValue(vm)!;

    [Fact]
    public async Task A2_reader_owner_tracks_typed_receipt_rejects_replacement_incarnation_and_keeps_warning_separate_L1003()
    {
        var readerPauseEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReaderPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseTargetId = string.Empty;
        var failNextReadId = string.Empty;

        await using var fixture = await Wave43Cluster1Fixture.CreateAsync(
            onReadSnapshotAsync: async (inner, accountId, messageId, incarnationToken, maxBytes, ct) =>
            {
                if (string.Equals(messageId, failNextReadId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Simulated reader verification fault.");
                }

                if (string.Equals(messageId, pauseTargetId, StringComparison.Ordinal) &&
                    !readerPauseEntered.Task.IsCompleted)
                {
                    readerPauseEntered.TrySetResult(true);
                    await releaseReaderPause.Task.WaitAsync(DefaultTimeout, ct);
                }

                return await inner.ReadSelectedMessageSnapshotAsync(accountId, messageId, incarnationToken, maxBytes, ct);
            });

        await fixture.SeedGmailAccountAsync("acct-w43-r");
        await fixture.SeedMessageAsync("acct-w43-r", "msg-r1", "Sender One <one@example.test>", "Reader One", "Body one", isRead: true);
        await fixture.SeedMessageAsync("acct-w43-r", "msg-r2", "Sender Two <two@example.test>", "Reader Two", "Body two", isRead: true);
        await fixture.SeedMessageAsync("acct-w43-r", "msg-r3", "Sender Three <three@example.test>", "Reader Three", "Body three", isRead: true);
        await fixture.InitializeAndOpenMailAsync(expectedMinimumMessages: 3);

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            var r1 = Assert.Single(vm.Messages, m => m.Id == "msg-r1");
            vm.SelectedMessage = r1;
            return true;
        });

        await fixture.WaitUntilOnActorAsync(
            () => IsVerifiedContentPresented(vm) && vm.SelectedMessage?.Id == "msg-r1" && vm.SelectedMessageDetail.MessageId == "msg-r1",
            () => $"Initial r1 verify failed: verified={IsVerifiedContentPresented(vm)}, sel={vm.SelectedMessage?.Id}, detail={vm.SelectedMessageDetail.MessageId}");

        object? witnessR1 = null;
        Task pausedR1Task = null!;
        await fixture.OnActorAsync(() =>
        {
            witnessR1 = CaptureMailReaderAdmissionWitnessMethod.Invoke(vm, [true]);
            pauseTargetId = "msg-r1";
            pausedR1Task = (Task)ReadSelectedMessageAsyncMethod.Invoke(vm, [CancellationToken.None, null, witnessR1, false, null, null])!;
            return true;
        });

        await readerPauseEntered.Task.WaitAsync(DefaultTimeout);

        // Supersede msg-r1 while its snapshot read is paused by selecting msg-r2 on verified list.
        await fixture.OnActorAsync(() =>
        {
            var r2 = Assert.Single(vm.Messages, m => m.Id == "msg-r2");
            vm.SelectedMessage = r2;
            return true;
        });

        releaseReaderPause.TrySetResult(true);
        var pausedR1Completion = await AwaitCompletionAsync(pausedR1Task);
        Assert.Equal("Superseded", pausedR1Completion.GetType().GetProperty("Kind")!.GetValue(pausedR1Completion)?.ToString());

        await fixture.WaitUntilOnActorAsync(
            () => IsVerifiedContentPresented(vm) && vm.SelectedMessage?.Id == "msg-r2" && vm.SelectedMessageDetail.MessageId == "msg-r2",
            () => $"r2 switch failed: verified={IsVerifiedContentPresented(vm)}, sel={vm.SelectedMessage?.Id}, detail={vm.SelectedMessageDetail.MessageId}");

        await fixture.OnActorAsync(() =>
        {
            var receiptObj = VerifiedMailReaderReceiptField.GetValue(vm);
            Assert.NotNull(receiptObj);
            var completion = receiptObj!.GetType().GetProperty("Completion")!.GetValue(receiptObj)!;
            var completionRow = (MessageRowViewModel?)completion.GetType().GetProperty("Row")!.GetValue(completion);
            Assert.Equal("msg-r2", completionRow?.Id);
            Assert.Equal(vm.SelectedMessage!.Summary.LocalIncarnationToken, vm.SelectedMessageDetail.LocalIncarnationToken);
            return true;
        });

        // Direct call using stale witness for msg-r1 while msg-r2 is active must return Superseded and keep msg-r2 detail intact.
        var staleTaskObj = await fixture.OnActorAsync(() =>
            ReadSelectedMessageAsyncMethod.Invoke(vm, [CancellationToken.None, null, witnessR1, false, null, null])!);
        var staleCompletion = await AwaitCompletionAsync((Task)staleTaskObj!);
        var staleKind = staleCompletion.GetType().GetProperty("Kind")!.GetValue(staleCompletion)?.ToString();
        Assert.Equal("Superseded", staleKind);

        await fixture.OnActorAsync(() =>
        {
            Assert.Equal("msg-r2", vm.SelectedMessageDetail.MessageId);
            Assert.True(IsVerifiedContentPresented(vm));
            return true;
        });

        // Verify held warning text stays separate from VerifiedContent truth when snapshot verification throws.
        failNextReadId = "msg-r3";
        await fixture.OnActorAsync(() =>
        {
            var r3 = Assert.Single(vm.Messages, m => m.Id == "msg-r3");
            vm.SelectedMessage = r3;
            return true;
        });

        await fixture.WaitUntilOnActorAsync(
            () => !IsVerifiedContentPresented(vm) &&
                  vm.SelectedMessageReminderStatus.Contains("could not be verified", StringComparison.OrdinalIgnoreCase),
            () => $"msg-r3 fault wait failed: verified={IsVerifiedContentPresented(vm)}, status='{vm.SelectedMessageReminderStatus}', headline='{vm.StatusText}'");

        await fixture.OnActorAsync(() =>
        {
            Assert.Null(vm.SelectedMessage);
            Assert.False(IsVerifiedContentPresented(vm));
            Assert.Null(VerifiedMailReaderReceiptField.GetValue(vm));
            Assert.Same(MessageDetailViewModel.Empty, vm.SelectedMessageDetail);
            return true;
        });
    }

    [Fact]
    public async Task A2_reader_durable_mark_read_preserves_acknowledged_receipt_and_skips_reissue_on_already_read_L1014()
    {
        var reminderReadPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReminderRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseRemindersNext = false;

        await using var fixture = await Wave43Cluster1Fixture.CreateAsync(
            onSecretReadAsync: async (name, ct, innerRead) =>
            {
                if (pauseRemindersNext &&
                    string.Equals(name, ReminderSecretName, StringComparison.Ordinal) &&
                    !reminderReadPaused.Task.IsCompleted)
                {
                    pauseRemindersNext = false;
                    reminderReadPaused.TrySetResult(true);
                    await releaseReminderRead.Task.WaitAsync(DefaultTimeout, ct);
                }

                return await innerRead(ct);
            });

        await fixture.SeedImapAccountAsync("acct-w43-mr");
        await fixture.SeedMessageAsync("acct-w43-mr", "msg-unread", "Sender <u@example.test>", "Unread Target", "Unread body", isRead: false);
        await fixture.SeedMessageAsync("acct-w43-mr", "msg-already", "Sender <r@example.test>", "Already Read", "Read body", isRead: true);
        await fixture.InitializeAndOpenMailAsync(expectedMinimumMessages: 2);

        var vm = fixture.ViewModel;
        // Select already-read first so msg-unread selection afterwards cannot hit ReferenceEquals short-circuit.
        await fixture.OnActorAsync(() =>
        {
            vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-already");
            return true;
        });
        await fixture.WaitUntilOnActorAsync(() =>
            IsVerifiedContentPresented(vm) && vm.SelectedMessage?.Id == "msg-already");

        await (await fixture.OnActorAsync(() => vm.MarkOpenedMessagesReadCommand.ExecuteAsync(null)));
        Assert.True(await fixture.OnActorAsync(() => vm.MarkSelectedMessageRead));
        await fixture.WaitUntilOnActorAsync(
            () => IsVerifiedContentPresented(vm) && vm.Messages.Any(m => m.Id == "msg-unread"),
            () => $"Post-MarkOpenedMessagesRead refresh failed: verified={IsVerifiedContentPresented(vm)}, msgs={vm.Messages.Count}");

        await fixture.OnActorAsync(() =>
        {
            var unread = Assert.Single(vm.Messages, m => m.Id == "msg-unread");
            vm.SelectedMessage = unread;
            return true;
        });

        await fixture.WaitUntilOnActorAsync(
            () => IsVerifiedContentPresented(vm) && vm.SelectedMessage?.Id == "msg-unread" && vm.SelectedMessageDetail.MessageId == "msg-unread",
            () => $"msg-unread wait failed: verified={IsVerifiedContentPresented(vm)}, sel={vm.SelectedMessage?.Id}, detail={vm.SelectedMessageDetail.MessageId}");

        var storedAfterFirstOpen = await fixture.Store.ReadMessageAsync("msg-unread", CancellationToken.None);
        Assert.NotNull(storedAfterFirstOpen);
        Assert.True(storedAfterFirstOpen!.Summary.IsRead);

        var opsAfterFirstOpen = await fixture.Store.ListQueuedOperationSummariesAsync(50, CancellationToken.None);
        var markReadOpsAfterFirstOpen = opsAfterFirstOpen.Count(op => op.Kind == MessageOperationKind.MarkRead && op.MessageId == "msg-unread");
        Assert.Equal(1, markReadOpsAfterFirstOpen);

        // Now test AlreadyRead path explicitly on msg-already: zero new MarkRead queue operations.
        var opsBeforeAlready = (await fixture.Store.ListQueuedOperationSummariesAsync(50, CancellationToken.None))
            .Count(op => op.Kind == MessageOperationKind.MarkRead);

        await fixture.OnActorAsync(() =>
        {
            var already = Assert.Single(vm.Messages, m => m.Id == "msg-already");
            vm.SelectedMessage = already;
            return true;
        });
        await fixture.WaitUntilOnActorAsync(() =>
            IsVerifiedContentPresented(vm) && vm.SelectedMessage?.Id == "msg-already" && vm.SelectedMessageDetail.MessageId == "msg-already");

        object? alreadyTask = await fixture.OnActorAsync(() =>
        {
            var witnessAlready = CaptureMailReaderAdmissionWitnessMethod.Invoke(vm, [true]);
            return ReadSelectedMessageAsyncMethod.Invoke(vm, [CancellationToken.None, null, witnessAlready, false, null, null])!;
        });
        var alreadyCompletion = await AwaitCompletionAsync((Task)alreadyTask!);
        Assert.Equal("AlreadyRead", alreadyCompletion.GetType().GetProperty("AutoMarkReadEffect")!.GetValue(alreadyCompletion)?.ToString());
        var opsAfterAlready = (await fixture.Store.ListQueuedOperationSummariesAsync(50, CancellationToken.None))
            .Count(op => op.Kind == MessageOperationKind.MarkRead);
        Assert.Equal(opsBeforeAlready, opsAfterAlready);

        // Now verify superseded display after acknowledged commit preserves Acknowledged + exact Source + QueueOperationId.
        await fixture.SeedMessageAsync("acct-w43-mr", "msg-unread-3", "Sender <u3@example.test>", "Unread Three", "Body 3", isRead: false);
        await (await fixture.OnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() => IsVerifiedContentPresented(vm) && vm.Messages.Any(m => m.Id == "msg-unread-3"));

        object? directTaskObj = null;
        await fixture.OnActorAsync(() =>
        {
            var unread3 = Assert.Single(vm.Messages, m => m.Id == "msg-unread-3");
            vm.MarkSelectedMessageRead = false;
            vm.SelectedMessage = unread3;
            return true;
        });
        await fixture.WaitUntilOnActorAsync(() =>
            IsVerifiedContentPresented(vm) && vm.SelectedMessage?.Id == "msg-unread-3" && vm.SelectedMessageDetail.MessageId == "msg-unread-3");

        await fixture.OnActorAsync(() =>
        {
            vm.MarkSelectedMessageRead = true;
            var witness3 = CaptureMailReaderAdmissionWitnessMethod.Invoke(vm, [true]);
            pauseRemindersNext = true;
            directTaskObj = ReadSelectedMessageAsyncMethod.Invoke(vm, [CancellationToken.None, null, witness3, false, null, null]);
            return true;
        });

        await reminderReadPaused.Task.WaitAsync(DefaultTimeout);

        // Supersede the reader to msg-already while msg-unread-3 display completion awaits reminders.
        await fixture.OnActorAsync(() =>
        {
            var already = Assert.Single(vm.Messages, m => m.Id == "msg-already");
            vm.SelectedMessage = already;
            return true;
        });

        releaseReminderRead.TrySetResult(true);
        var supersededCompletion = await AwaitCompletionAsync((Task)directTaskObj!);

        Assert.Equal("Superseded", supersededCompletion.GetType().GetProperty("Kind")!.GetValue(supersededCompletion)?.ToString());
        Assert.Equal("Acknowledged", supersededCompletion.GetType().GetProperty("AutoMarkReadEffect")!.GetValue(supersededCompletion)?.ToString());
        var sourceObj = supersededCompletion.GetType().GetProperty("AutoMarkReadSource")!.GetValue(supersededCompletion);
        Assert.NotNull(sourceObj);
        Assert.Equal("msg-unread-3", sourceObj!.GetType().GetProperty("MessageId")!.GetValue(sourceObj)?.ToString());
        Assert.False(string.IsNullOrWhiteSpace(supersededCompletion.GetType().GetProperty("AutoMarkReadQueueOperationId")!.GetValue(supersededCompletion)?.ToString()));
    }

    [Fact]
    public async Task A2_all_mail_return_protects_newer_reader_and_loading_intent_while_restoring_prior_view_and_recovering_held_state_L1015()
    {
        await using var fixture = await Wave43Cluster1Fixture.CreateAsync();
        await fixture.SeedImapAccountAsync("acct-w43-ret", includeAllMail: true);
        await fixture.SeedMessageAsync("acct-w43-ret", "msg-ret-1", "alice@example.test", "Quarterly Target", "Quarterly body", isRead: true);
        await fixture.SeedMessageAsync("acct-w43-ret", "msg-ret-2", "bob@example.test", "Unrelated Archive", "Archive body", isRead: true, folderSuffix: "allmail");
        await fixture.InitializeAndOpenMailAsync(expectedMinimumMessages: 1);

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.SearchText = "Quarterly";
            return true;
        });
        await (await fixture.OnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() => IsVerifiedContentPresented(vm) && vm.MailLoading.IsReady && vm.Messages.Any(m => m.Id == "msg-ret-1"));

        // Enter All Mail: clears SearchText, switches to All Mail aggregate, and records Return state.
        await (await fixture.OnActorAsync(() => vm.ShowAllMailCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() =>
            IsVerifiedContentPresented(vm) &&
            vm.SelectedFolder?.IsAllMailAggregate == true &&
            vm.CanRestorePreviousMailView &&
            vm.MailLoading.IsReady);

        Assert.Equal(string.Empty, await fixture.OnActorAsync(() => vm.SearchText));

        // Positive Return restores Inbox + SearchText ("Quarterly") + clears CanRestorePreviousMailView.
        await (await fixture.OnActorAsync(() => vm.RestorePreviousMailViewCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() =>
            IsVerifiedContentPresented(vm) &&
            vm.SelectedFolder?.IsAllMailAggregate == false &&
            !vm.CanRestorePreviousMailView &&
            vm.MailLoading.IsReady &&
            vm.SearchText == "Quarterly");

        // Re-enter All Mail and inject a newer Loading intent during PropertyChanging of Return -> old Return must refuse without overwriting newer status or leaving mask stuck.
        await (await fixture.OnActorAsync(() => vm.ShowAllMailCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() => IsVerifiedContentPresented(vm) && vm.SelectedFolder?.IsAllMailAggregate == true && vm.CanRestorePreviousMailView);

        var injectedNewerLoading = false;
        Task returnTask = null!;
        await fixture.OnActorAsync(() =>
        {
            void InterceptLoadingChanging(object? s, PropertyChangingEventArgs e)
            {
                if (!injectedNewerLoading && e.PropertyName == nameof(LoadingStateViewModel.State))
                {
                    injectedNewerLoading = true;
                    vm.MailLoading.TrySetLoadingOwned("External newer navigation load", static () => true);
                }
            }

            vm.MailLoading.PropertyChanging += InterceptLoadingChanging;
            try
            {
                returnTask = vm.RestorePreviousMailViewCommand.ExecuteAsync(null);
            }
            finally
            {
                vm.MailLoading.PropertyChanging -= InterceptLoadingChanging;
            }
            return true;
        });

        await returnTask.WaitAsync(DefaultTimeout);
        await fixture.WaitUntilOnActorAsync(
            () => !(bool)IsAllMailReturnPendingField.GetValue(vm)!,
            () => $"Held return mask did not clear: pending={IsAllMailReturnPendingField.GetValue(vm)}, detail='{vm.MailLoading.Detail}'");

        await fixture.OnActorAsync(() =>
        {
            Assert.True(injectedNewerLoading);
            Assert.Equal("External newer navigation load", vm.MailLoading.Detail);
            Assert.True(vm.CanRestorePreviousMailView);
            return true;
        });

        // Recover cleanly with an explicit refresh and confirm list interaction unlocks cleanly.
        await (await fixture.OnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(
            () => vm.IsMailListInteractionEnabled && IsVerifiedContentPresented(vm),
            () => $"Post-return recovery failed: enabled={vm.IsMailListInteractionEnabled}, verified={IsVerifiedContentPresented(vm)}");
    }

    [Fact]
    public async Task A2_q1_historical_queue_liveness_marshals_off_actor_bounds_feedback_and_joins_close_L1170()
    {
        var firstObserveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstObserve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observeCount = 0;

        await using var fixture = await Wave43Cluster1Fixture.CreateAsync(
            onObserveHistoricalAsync: async (inner, accountId, cursor, ct) =>
            {
                var call = Interlocked.Increment(ref observeCount);
                if (call == 1 && !firstObserveEntered.Task.IsCompleted)
                {
                    firstObserveEntered.TrySetResult(true);
                    using var reg = ct.Register(() => releaseFirstObserve.TrySetCanceled(ct));
                    await releaseFirstObserve.Task.WaitAsync(DefaultTimeout, ct);
                }

                return await inner.ObserveHistoricalMailOwnershipAsync(accountId, cursor, ct);
            });

        await fixture.SeedImapAccountAsync("acct-h1");
        await fixture.SeedImapAccountAsync("acct-h2");
        await fixture.InitializeAndOpenMailAsync();

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            var firstAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-h1");
            vm.SelectedAccount = firstAccount;
            vm.OpenSettingsCompanionCommand.Execute(null);
            vm.ShowSettingsSectionCommand.Execute("accounts");
            return true;
        });

        await firstObserveEntered.Task.WaitAsync(DefaultTimeout);

        // Off-actor queue refresh request marshals to the bound actor and does not mutate off-actor state.
        await Task.Run(() => QueueHistoricalMailOwnershipRefreshMethod.Invoke(vm, null));

        // Switch to second account while first observation is paused; verify second account becomes active cleanly.
        await fixture.OnActorAsync(() =>
        {
            var secondAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-h2");
            vm.SelectedAccount = secondAccount;
            QueueHistoricalMailOwnershipRefreshMethod.Invoke(vm, null);
            return true;
        });

        releaseFirstObserve.TrySetResult(true);
        await fixture.WaitUntilOnActorAsync(() =>
            vm.SelectedAccount?.Id == "acct-h2" &&
            !string.IsNullOrWhiteSpace(vm.SelectedAccount.LocalMailOwnershipSummary));

        // Synchronous wait for explicit disposal verifies actual historical producer join before actor close.
        await fixture.DisposeViewModelAndVerifySettledAsync();
        Assert.Null(HistoricalOwnershipCurrentField.GetValue(vm));
    }

    [Fact]
    public async Task Folders_collection_actor_ownership_refuses_stale_query_and_off_actor_mutation_while_preserving_clean_reload_L1273()
    {
        var folderQueryPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFolderQuery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextFolderQuery = false;

        await using var fixture = await Wave43Cluster1Fixture.CreateAsync(
            onListFoldersAsync: async (inner, accountId, ct) =>
            {
                if (pauseNextFolderQuery && !folderQueryPaused.Task.IsCompleted)
                {
                    pauseNextFolderQuery = false;
                    folderQueryPaused.TrySetResult(true);
                    await releaseFolderQuery.Task.WaitAsync(DefaultTimeout, ct);
                }

                return await inner.ListFoldersAsync(accountId, ct);
            });

        await fixture.SeedImapAccountAsync("acct-f1");
        await fixture.SeedImapAccountAsync("acct-f2");
        await fixture.SeedMessageAsync("acct-f1", "msg-f1", "a@example.test", "Folder Msg 1", "Body 1", isRead: true);
        await fixture.SeedMessageAsync("acct-f2", "msg-f2", "b@example.test", "Folder Msg 2", "Body 2", isRead: true);
        await fixture.InitializeAndOpenMailAsync(expectedMinimumMessages: 1);

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-f1");
            return true;
        });
        await fixture.WaitUntilOnActorAsync(
            () => IsVerifiedContentPresented(vm) && vm.SelectedAccount?.Id == "acct-f1" && vm.Folders.Any(f => f.AccountId == "acct-f1" && f.Kind == WellKnownFolder.Inbox),
            () => $"acct-f1 folders failed: verified={IsVerifiedContentPresented(vm)}, acct={vm.SelectedAccount?.Id}, folders={vm.Folders.Count}");

        // Off-actor call to TryPublishFolderProjection must return false without mutating Folders.
        var initialFolderCount = await fixture.OnActorAsync(() => vm.Folders.Count);
        var ticketObj = await fixture.OnActorAsync(() =>
        {
            var gen = (long)FolderLoadGenerationField.GetValue(vm)!;
            return CaptureFolderProjectionTicketMethod.Invoke(vm, [vm.SelectedAccount!, gen, CancellationToken.None])!;
        });

        var offActorException = await Assert.ThrowsAsync<TargetInvocationException>(() => Task.Run(() =>
            TryPublishFolderProjectionMethod.Invoke(
                vm,
                [ticketObj, Array.Empty<MailFolder>(), Array.Empty<MailLabel>(), Array.Empty<FolderNodeViewModel>(), null, null, null, null, null, null, null])));
        Assert.IsType<StatusPresentationAffinityException>(offActorException.InnerException);
        Assert.Equal(initialFolderCount, await fixture.OnActorAsync(() => vm.Folders.Count));

        // Start a folder/mailbox refresh on acct-f1, pause inside ListFoldersAsync, then switch to acct-f2 mid-flight:
        // stale acct-f1 folder query must refuse cleanly without clobbering acct-f2 Folders or breaking newer account intent.
        pauseNextFolderQuery = true;
        Task refreshTask = null!;
        await fixture.OnActorAsync(() =>
        {
            refreshTask = vm.RefreshCommand.ExecuteAsync(null);
            return true;
        });

        await folderQueryPaused.Task.WaitAsync(DefaultTimeout);

        await fixture.OnActorAsync(() =>
        {
            vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-f2");
            return true;
        });
        await fixture.WaitUntilOnActorAsync(
            () => IsVerifiedContentPresented(vm) && vm.SelectedAccount?.Id == "acct-f2" && vm.Folders.Any(f => f.AccountId == "acct-f2" && f.Kind == WellKnownFolder.Inbox),
            () => $"acct-f2 switch failed: verified={IsVerifiedContentPresented(vm)}, acct={vm.SelectedAccount?.Id}, folders={string.Join(",", vm.Folders.Select(f => f.AccountId))}");

        releaseFolderQuery.TrySetResult(true);
        await refreshTask.WaitAsync(DefaultTimeout);

        // Clean uninterrupted refresh succeeds and keeps acct-f2 Folders populated + Ready.
        await (await fixture.OnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null)));
        await fixture.WaitUntilOnActorAsync(() =>
            vm.MailLoading.IsReady &&
            vm.SelectedAccount?.Id == "acct-f2" &&
            vm.Folders.Any(f => f.AccountId == "acct-f2" && f.Kind == WellKnownFolder.Inbox));
    }

    private static async Task<object> AwaitCompletionAsync(Task task)
    {
        await task.WaitAsync(DefaultTimeout);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    public interface IWave43StoreProxy :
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

    private class StoreInterceptorProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailQueryService, string, string, string, int, CancellationToken, Task<MailReaderSnapshot?>>? onReadSnapshotAsync;
        private Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFoldersAsync;
        private Func<IHistoricalMailOwnershipObserver, string, HistoricalMailOwnershipCursor?, CancellationToken, Task<HistoricalMailOwnershipObservation>>? onObserveHistoricalAsync;

        internal static IWave43StoreProxy Wrap(
            ILocalMailStore inner,
            Func<IMailQueryService, string, string, string, int, CancellationToken, Task<MailReaderSnapshot?>>? onReadSnapshotAsync,
            Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFoldersAsync,
            Func<IHistoricalMailOwnershipObserver, string, HistoricalMailOwnershipCursor?, CancellationToken, Task<HistoricalMailOwnershipObservation>>? onObserveHistoricalAsync)
        {
            var proxy = Create<IWave43StoreProxy, StoreInterceptorProxy>();
            var state = (StoreInterceptorProxy)(object)proxy;
            state.inner = inner;
            state.onReadSnapshotAsync = onReadSnapshotAsync;
            state.onListFoldersAsync = onListFoldersAsync;
            state.onObserveHistoricalAsync = onObserveHistoricalAsync;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMailQueryService.ReadSelectedMessageSnapshotAsync) &&
                onReadSnapshotAsync is not null &&
                args is [string accountId, string messageId, string incarnationToken, int maxBytes, CancellationToken ct])
            {
                return onReadSnapshotAsync((IMailQueryService)inner, accountId, messageId, incarnationToken, maxBytes, ct);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ListFoldersAsync) &&
                onListFoldersAsync is not null &&
                args is [var acctObj, CancellationToken listCt])
            {
                return onListFoldersAsync((IMailQueryService)inner, (string?)acctObj, listCt);
            }

            if (targetMethod.Name == nameof(IHistoricalMailOwnershipObserver.ObserveHistoricalMailOwnershipAsync) &&
                onObserveHistoricalAsync is not null &&
                args is [string histAcctId, var cursorObj, CancellationToken histCt])
            {
                return onObserveHistoricalAsync((IHistoricalMailOwnershipObserver)inner, histAcctId, (HistoricalMailOwnershipCursor?)cursorObj, histCt);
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

    private class SecretInterceptorProxy : DispatchProxy
    {
        private ISecretStore inner = null!;
        private Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onReadAsync;

        internal static ISecretStore Wrap(
            ISecretStore inner,
            Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onReadAsync)
        {
            var proxy = Create<ISecretStore, SecretInterceptorProxy>();
            var state = (SecretInterceptorProxy)(object)proxy;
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

    private class PlatformInterceptorProxy : DispatchProxy
    {
        private IPlatformServices inner = null!;
        private ISecretStore secrets = null!;

        internal static IPlatformServices Wrap(IPlatformServices inner, ISecretStore secrets)
        {
            var proxy = Create<IPlatformServices, PlatformInterceptorProxy>();
            var state = (PlatformInterceptorProxy)(object)proxy;
            state.inner = inner;
            state.secrets = secrets;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == $"get_{nameof(IPlatformServices.SecretStore)}")
            {
                return secrets;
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

    private sealed class Wave43Cluster1Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider basePlatformProvider;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor actor;
        private bool viewModelDisposed;

        private Wave43Cluster1Fixture(
            string root,
            ServiceProvider basePlatformProvider,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            IWave43StoreProxy store,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            this.basePlatformProvider = basePlatformProvider;
            this.services = services;
            this.actor = actor;
            Store = store;
            ViewModel = viewModel;
        }

        internal IWave43StoreProxy Store { get; }
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task<Wave43Cluster1Fixture> CreateAsync(
            Func<IMailQueryService, string, string, string, int, CancellationToken, Task<MailReaderSnapshot?>>? onReadSnapshotAsync = null,
            Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFoldersAsync = null,
            Func<IHistoricalMailOwnershipObserver, string, HistoricalMailOwnershipCursor?, CancellationToken, Task<HistoricalMailOwnershipObservation>>? onObserveHistoricalAsync = null,
            Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onSecretReadAsync = null)
        {
            var root = Path.Combine(AppContext.BaseDirectory, ".w43-scratch", $"tapal-w43-c1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = new StatusPresentationHeadlessActor(pendingCapacity: 32);
            var basePlatformProvider = AppCompositionRoot.Build(root, headlessPresentationActor: actor.Binding, mcpPresentationHost: actor);
            var basePlatform = basePlatformProvider.GetRequiredService<IPlatformServices>();
            var wrappedSecrets = SecretInterceptorProxy.Wrap(basePlatform.SecretStore, onSecretReadAsync);
            var wrappedPlatform = PlatformInterceptorProxy.Wrap(basePlatform, wrappedSecrets);

            var services = AppCompositionRoot.Build(
                root,
                platformServices: wrappedPlatform,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);
            var wrappedStore = StoreInterceptorProxy.Wrap(innerStore, onReadSnapshotAsync, onListFoldersAsync, onObserveHistoricalAsync);
            var vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, wrappedPlatform, wrappedStore));
            return new Wave43Cluster1Fixture(root, basePlatformProvider, services, actor, wrappedStore, vm);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IPlatformServices platformServices,
            IWave43StoreProxy mailStore) =>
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

        internal async Task SeedGmailAccountAsync(string accountId)
        {
            var email = $"{accountId}@example.test";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var identities = services.GetRequiredService<LocalIdentityStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var identity = new MailIdentity($"{accountId}:primary", accountId, email, accountId, null);
            var draft = new StoredImapSmtpAccount(accountId, accountId, email, "gmail", "imap.gmail.com", 993, MailTransportSecurity.SslTls,
                "smtp.gmail.com", 465, MailTransportSecurity.SslTls, MailAuthenticationKind.OAuth2Bearer, email, $"secret-{accountId}", 100, true)
            {
                Identities = [identity],
                GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, $"sub-{accountId}"),
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var prov = await config.BeginGmailProvisioningAsync(draft, owner, CancellationToken.None);
            await config.SaveAsync(prov.Account, CancellationToken.None, owner);
            await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
            await Store.UpsertAccountAsync(
                new MailAccount(accountId, accountId, email, MailProviderKind.Gmail, true) { AccountIncarnationId = prov.Account.AccountIncarnationId },
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
        }

        internal async Task SeedImapAccountAsync(string accountId, bool includeAllMail = false)
        {
            var email = $"{accountId}@example.test";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var identities = services.GetRequiredService<LocalIdentityStore>();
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
            var folders = new List<MailFolder>
            {
                new($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
            };
            if (includeAllMail)
            {
                folders.Add(new MailFolder($"{accountId}-allmail", issued.AccountId, "All Mail", WellKnownFolder.Archive, "Archive", 0, 0));
            }
            await Store.UpsertFoldersAsync(folders, CancellationToken.None);
        }

        internal async Task SeedMessageAsync(
            string accountId,
            string messageId,
            string from,
            string subject,
            string body,
            bool isRead,
            string folderSuffix = "inbox")
        {
            var email = $"{accountId}@example.test";
            var folderId = $"{accountId}-{folderSuffix}";
            var summary = new MailMessageSummary(
                messageId, accountId, folderId, from, [email], [],
                subject, body, DateTimeOffset.UtcNow, isRead, false, false, null, $"18d00000{messageId.GetHashCode():x8}");
            await Store.UpsertMessageAsync(
                new MailMessage(summary, body, $"<p>{body}</p>", [], [], false),
                rawMimeStorageKey: null, CancellationToken.None);
        }

        internal async Task InitializeAndOpenMailAsync(int expectedMinimumMessages = 0)
        {
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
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

        internal Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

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

        internal async Task DisposeViewModelAndVerifySettledAsync()
        {
            if (viewModelDisposed) return;
            viewModelDisposed = true;
            await (await OnActorAsync(() => ViewModel.DisposeAsync().AsTask()));
            await actor.CloseAdmission();
            await actor.Completion;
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
            await DisposeViewModelAndVerifySettledAsync();
            await services.DisposeAsync();
            await basePlatformProvider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
