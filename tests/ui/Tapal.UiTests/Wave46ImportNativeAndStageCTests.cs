// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Text;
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

public sealed class Wave46ImportNativeAndStageCTests
{
    static Wave46ImportNativeAndStageCTests()
    {
        SqliteRuntime.Initialize();
    }

    // L2163: Local EML stream import via ApplyAcceptedImportFileSelection -> ImportEmlMessagesCommand
    // creates local-imported-mail with IsEnabled=false (is_enabled=0, account_incarnation_id=NULL),
    // loads verified selected reader on SelectedFolder -> RefreshCommand without Loading=Error,
    // and keeps older import run headlines isolated after source generation changes.
    [Fact]
    public async Task Eml_import_selects_verified_local_archive_reader_and_isolates_older_run_headlines_L2163()
    {
        var root = CreateWorkspaceScratchDir("w46-eml-reader");
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            await SeedProvisionedImapAccountAsync(
                services,
                store,
                "acct-w46-eml",
                messages: [("msg-host-1", "inbox", "Host Message", "host@example.com")]);

            await MarkOnboardingCompletedAsync(services);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Accounts.Any(a => a.Id == "acct-w46-eml"));

            const string emlRaw =
                "From: sender@archive.example\r\n" +
                "To: acct-w46-eml@example.com\r\n" +
                "Subject: Wave46 Stream EML Subject\r\n" +
                "Message-ID: <w46-import-reader-001@archive.example>\r\n" +
                "Date: Wed, 23 Dec 2026 11:15:00 +0000\r\n" +
                "\r\nVerified stream EML reader body.\r\n";
            var proxyFile = Wave43ImportExportFilesAndBacklogTests.InMemoryStorageFileProxy.Create(
                "wave46-import.eml",
                Encoding.UTF8.GetBytes(emlRaw));

            EventHandler<MailImportSourcePickerRequestedEventArgs> pickerHandler = (_, args) =>
            {
                if (args.Kind == MailImportSourcePickerKind.File)
                {
                    vm.ApplyAcceptedImportFileSelection(proxyFile, args.PickerGeneration, args.SourceGeneration);
                }
            };

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.MailImportSourcePickerRequested += pickerHandler;
                vm.ChooseMailImportFileCommand.Execute(null);
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.ImportEmlMessagesCommand.ExecuteAsync(null));
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.MailImportSourcePickerRequested -= pickerHandler;
                return true;
            });

            await WaitUntilAsync(vm, () => vm.HasEmlImportProgress && vm.Accounts.Any(a => a.Id == "local-imported-mail"));
            var localAccount = Assert.Single(
                await store.ListAccountsAsync(CancellationToken.None),
                a => string.Equals(a.Id, "local-imported-mail", StringComparison.Ordinal));
            Assert.False(localAccount.IsEnabled);
            Assert.Null(localAccount.AccountIncarnationId);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "local-imported-mail");
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.SelectedAccount?.Id == "local-imported-mail" &&
                vm.Folders.Any(f => f.Id == "local-imported-mail-inbox"));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var importedFolder = Assert.Single(vm.Folders, f => f.Id == "local-imported-mail-inbox");
                Assert.Equal(1, importedFolder.Total);
                vm.SelectedFolder = importedFolder;
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RefreshCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () =>
                vm.MailLoading.IsReady &&
                vm.Messages.Count == 1 &&
                vm.SelectedMessage?.Subject == "Wave46 Stream EML Subject");

            var selectedSummary = await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.False(vm.MailLoading.IsError);
                Assert.True(vm.MailLoading.IsReady);
                Assert.Equal("local-imported-mail", vm.SelectedMessage!.AccountId);
                Assert.NotNull(vm.SelectedMessageDetail);
                Assert.True(vm.SelectedMessageDetail.HasUsableProjection);
                Assert.Contains("Verified stream EML reader body.", vm.SelectedMessageDetail.PlainTextBody, StringComparison.Ordinal);
                return vm.SelectedMessage.Summary;
            });

            Assert.False(string.IsNullOrWhiteSpace(selectedSummary.LocalIncarnationToken));
            var snapshot = await services.GetRequiredService<IMailQueryService>().ReadSelectedMessageSnapshotAsync(
                "local-imported-mail",
                selectedSummary.Id,
                selectedSummary.LocalIncarnationToken!,
                64 * 1024,
                CancellationToken.None);
            Assert.NotNull(snapshot);
            Assert.Equal(MailReaderRawStatus.Complete, snapshot!.RawStatus);
            var localSource = Assert.IsType<LocalArchiveMessageSource>(snapshot.LocalArchiveSource);
            Assert.Equal("local-imported-mail", localSource.AccountId);
            Assert.Equal("local-imported-mail-inbox", localSource.FolderId);

            // Source-generation ownership: changing typed import path advances source generation and leaves
            // independent mailbox refresh headlines free of stale import headline overwrite.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.MailImportPath = Path.Combine(root, "newer-source-selection.eml");
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RefreshCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.NotEqual("EML message results received", vm.StatusText);
                Assert.Single(vm.Messages);
                return true;
            });
        }
        finally
        {
            await DisposeUiTestAsync(vm, services, root);
        }
    }

    // L1223: Command-palette dispatch captures original message, MoveTarget, LabelTarget, and bulk-selection
    // intent revisions before closing or clearing the palette, blocks retargeting and A->B->A target churn,
    // handles reentrant query edits safely, and records guarded audits on clean dispatch.
    [Fact]
    public async Task Command_palette_original_mail_dispatch_blocks_retargeting_and_aba_target_changes_L1223()
    {
        var root = CreateWorkspaceScratchDir("w46-cmd-palette");
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            await SeedProvisionedImapAccountAsync(
                services,
                store,
                "acct-w46-pal",
                extraFolders: [("archive", WellKnownFolder.Archive, "Archive"), ("project", WellKnownFolder.Custom, "Project")],
                labels: [("lbl-proj", "Project"), ("lbl-news", "Newsletter")],
                messages:
                [
                    ("msg-pal-1", "inbox", "Palette First Message", "first@example.com"),
                    ("msg-pal-2", "inbox", "Palette Second Message", "second@example.com")
                ]);
            await MarkOnboardingCompletedAsync(services);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Messages.Count == 2 && vm.VisibleSelectedMessage is not null);

            // 1. Retargeting SelectedMessage inside IsCommandPaletteOpen close callback blocks archive execution.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-pal-1");
                return true;
            });
            await WaitUntilAsync(vm, () => vm.VisibleSelectedMessage?.Id == "msg-pal-1" && vm.SelectedMessageDetail.MessageId == "msg-pal-1");
            var closeHookFired = false;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var second = Assert.Single(vm.Messages, m => m.Id == "msg-pal-2");
                vm.OpenCommandPaletteCommand.Execute(null);
                vm.CommandPaletteQuery = "archive";
                Assert.Equal("archive", vm.SelectedCommandPaletteItem?.ActionKey);
                Assert.True(vm.CanRunSelectedCommandPaletteAction);

                void OnPaletteClosing(object? _, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.IsCommandPaletteOpen) && !vm.IsCommandPaletteOpen)
                    {
                        closeHookFired = true;
                        vm.PropertyChanged -= OnPaletteClosing;
                        vm.SelectedMessage = second;
                    }
                }

                vm.PropertyChanged += OnPaletteClosing;
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RunSelectedCommandPaletteActionCommand.ExecuteAsync(null));
            Assert.True(closeHookFired);

            var storedAfterSwitch = await store.ListMessagesAsync("acct-w46-pal", "acct-w46-pal-inbox", new PageRequest(0, 10), CancellationToken.None);
            Assert.Equal(2, storedAfterSwitch.Items.Count);
            Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));
            await WaitUntilAsync(vm, () => vm.VisibleSelectedMessage?.Id == "msg-pal-2" && vm.SelectedMessageDetail.MessageId == "msg-pal-2");

            // 2. A->B->A SelectedMoveTarget churn inside close callback blocks "move" dispatch despite equal final reference.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-pal-1");
                return true;
            });
            await WaitUntilAsync(vm, () => vm.VisibleSelectedMessage?.Id == "msg-pal-1" && vm.SelectedMessageDetail.MessageId == "msg-pal-1");
            var moveCloseHookFired = false;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var archiveTarget = Assert.Single(vm.MoveTargets, t => t.FolderId == "acct-w46-pal-archive");
                var projectTarget = Assert.Single(vm.MoveTargets, t => t.FolderId == "acct-w46-pal-project");
                vm.SelectedMoveTarget = archiveTarget;
                vm.OpenCommandPaletteCommand.Execute(null);
                vm.CommandPaletteQuery = "move";
                Assert.Equal("move", vm.SelectedCommandPaletteItem?.ActionKey);
                Assert.True(vm.CanRunSelectedCommandPaletteAction);

                void OnMovePaletteClosing(object? _, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.IsCommandPaletteOpen) && !vm.IsCommandPaletteOpen)
                    {
                        moveCloseHookFired = true;
                        vm.PropertyChanged -= OnMovePaletteClosing;
                        vm.SelectedMoveTarget = projectTarget;
                        vm.SelectedMoveTarget = archiveTarget;
                    }
                }

                vm.PropertyChanged += OnMovePaletteClosing;
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RunSelectedCommandPaletteActionCommand.ExecuteAsync(null));
            Assert.True(moveCloseHookFired);
            Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));

            // 3. A->B->A SelectedLabelTarget churn inside close callback blocks "label" dispatch.
            var labelCloseHookFired = false;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var projLabel = Assert.Single(vm.LabelTargets, l => l.Id == "lbl-proj");
                var newsLabel = Assert.Single(vm.LabelTargets, l => l.Id == "lbl-news");
                vm.SelectedLabelTarget = projLabel;
                vm.OpenCommandPaletteCommand.Execute(null);
                vm.CommandPaletteQuery = "label";
                Assert.Equal("label", vm.SelectedCommandPaletteItem?.ActionKey);
                Assert.True(vm.CanRunSelectedCommandPaletteAction);

                void OnLabelPaletteClosing(object? _, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.IsCommandPaletteOpen) && !vm.IsCommandPaletteOpen)
                    {
                        labelCloseHookFired = true;
                        vm.PropertyChanged -= OnLabelPaletteClosing;
                        vm.SelectedLabelTarget = newsLabel;
                        vm.SelectedLabelTarget = projLabel;
                    }
                }

                vm.PropertyChanged += OnLabelPaletteClosing;
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RunSelectedCommandPaletteActionCommand.ExecuteAsync(null));
            Assert.True(labelCloseHookFired);
            Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));

            // 4. A->B->A bulk selection churn inside close callback blocks "flag" dispatch.
            var bulkCloseHookFired = false;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var first = Assert.Single(vm.Messages, m => m.Id == "msg-pal-1");
                vm.OpenCommandPaletteCommand.Execute(null);
                vm.CommandPaletteQuery = "flag";
                Assert.Equal("flag", vm.SelectedCommandPaletteItem?.ActionKey);
                Assert.True(vm.CanRunSelectedCommandPaletteAction);

                void OnBulkPaletteClosing(object? _, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.IsCommandPaletteOpen) && !vm.IsCommandPaletteOpen)
                    {
                        bulkCloseHookFired = true;
                        vm.PropertyChanged -= OnBulkPaletteClosing;
                        first.IsSelected = true;
                        first.IsSelected = false;
                    }
                }

                vm.PropertyChanged += OnBulkPaletteClosing;
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RunSelectedCommandPaletteActionCommand.ExecuteAsync(null));
            Assert.True(bulkCloseHookFired);
            Assert.Empty(await store.ListQueuedOperationsAsync(10, CancellationToken.None));

            // 5. Reentrant CommandPaletteQuery mutation during CollectionChanged settles onto the newer query safely.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenCommandPaletteCommand.Execute(null);
                var injected = false;
                void OnPaletteCollectionChanged(object? _, NotifyCollectionChangedEventArgs e)
                {
                    if (!injected && e.Action == NotifyCollectionChangedAction.Reset)
                    {
                        injected = true;
                        vm.CommandPaletteItems.CollectionChanged -= OnPaletteCollectionChanged;
                        vm.CommandPaletteQuery = "flag";
                    }
                }

                vm.CommandPaletteItems.CollectionChanged += OnPaletteCollectionChanged;
                vm.CommandPaletteQuery = "archive";
                Assert.True(vm.HasCommandPaletteResults);
                Assert.Equal("flag", vm.SelectedCommandPaletteItem?.ActionKey);
                Assert.True(vm.CanRunSelectedCommandPaletteAction);
                return true;
            });

            // 6. Clean unchanged Command Palette dispatch executes and records guarded audit entry.
            var auditBefore = await TestLiveUiDispatcher.InvokeAsync(() => vm.AuditLog.Count);
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RunSelectedCommandPaletteActionCommand.ExecuteAsync(null));
            var flaggedMsg = Assert.IsType<MailMessage>(await store.ReadMessageAsync("msg-pal-1", CancellationToken.None));
            Assert.True(flaggedMsg.Summary.IsFlagged);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.True(vm.AuditLog.Count > auditBefore);
                Assert.Contains(vm.AuditLog, a => a.Action == "Commands action" && a.Target == "Flag");
                return true;
            });
        }
        finally
        {
            await DisposeUiTestAsync(vm, services, root);
        }
    }

    // L1201: Generic native mail action wrapper serializes on nativeMailActionLock, fences late faults
    // after selection change without polluting newer MailLoading/StatusText/AuditLog, tracks reviewable
    // outcomes + acknowledgment, refuses queued waits on close (HeldBeforeStart) without throwing,
    // and joins already-started work during DisposeAsync.
    [Fact]
    public async Task Native_mail_action_wrapper_joins_close_cancels_queued_wait_and_fences_late_faults_L1201()
    {
        var root = CreateWorkspaceScratchDir("w46-native-queue");
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        var faultGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            await SeedProvisionedImapAccountAsync(
                services,
                store,
                "acct-w46-nat",
                messages:
                [
                    ("msg-nat-1", "inbox", "Native Action First", "one@example.com"),
                    ("msg-nat-2", "inbox", "Native Action Second", "two@example.com")
                ]);
            await MarkOnboardingCompletedAsync(services);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Messages.Count == 2);

            // 1. Real native search queues via QueueNativeMailAction, populates NativeMailOutcomeReviewItems,
            //    and supports Review -> Acknowledge settled custody transfer.
            var searchAccepted = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.TryRunNativeAccessibilityAction("mail-search:Native Action First"));
            Assert.True(searchAccepted);
            var firstAttempt = await vm.WaitForLatestNativeMailAttemptAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(NativeMailAttemptDisposition.HandlerReturned, firstAttempt.Disposition);
            Assert.True(firstAttempt.MayHaveStarted);

            await WaitUntilAsync(vm, () => vm.NativeMailOutcomeReviewItems.Count > 0);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var reviewItem = vm.NativeMailOutcomeReviewItems[0];
                vm.ReviewNativeMailOutcomeCommand.Execute(reviewItem);
                Assert.True(vm.HasReviewedNativeMailOutcome);
                Assert.True(vm.AcknowledgeReviewedNativeMailOutcomeCommand.CanExecute(null));
                vm.AcknowledgeReviewedNativeMailOutcomeCommand.Execute(null);
                Assert.False(vm.AcknowledgeReviewedNativeMailOutcomeCommand.CanExecute(null));
                return true;
            });

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SearchText = string.Empty;
                return vm.RefreshCommand.ExecuteAsync(null);
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Messages.Count == 2);

            // 2. Drive QueueNativeMailAction directly to verify late-fault fencing after supersession +
            //    unstarted queued waiter cancellation (HeldBeforeStart) + started runner join on DisposeAsync.
            var queueMethod = typeof(MainWindowViewModel).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(m => m.Name == "QueueNativeMailAction" && m.GetParameters().Length == 6);
            var closeMethod = typeof(MainWindowViewModel).GetMethod(
                "CloseNativeMailQueueOwnershipAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            var faultEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task<NativeMailAttemptResult>? faultResult = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Func<Task> lateFaultAction = async () =>
                {
                    faultEntered.TrySetResult(true);
                    await faultGate.Task.ConfigureAwait(false);
                    throw new InvalidOperationException("Simulated delayed native mail fault.");
                };
                object?[] args = [lateFaultAction, "Late fault action", null, null, null, false];
                Assert.True((bool)queueMethod.Invoke(vm, args)!);
                faultResult = (Task<NativeMailAttemptResult>)args[4]!;
                return true;
            });

            await faultEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Change selection so original scope becomes stale before the fault triggers, then clear wait via fault.
            var auditBeforeFault = await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-nat-2");
                return vm.AuditLog.Count;
            });
            await WaitUntilAsync(vm, () => vm.SelectedMessageDetail.MessageId == "msg-nat-2");
            faultGate.TrySetResult(true);
            var faultAttempt = await faultResult!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(NativeMailAttemptDisposition.UnconfirmedAfterStart, faultAttempt.Disposition);
            Assert.True(faultAttempt.MayHaveStarted);
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.False(vm.MailLoading.IsError);
                Assert.Equal(auditBeforeFault, vm.AuditLog.Count);
                return true;
            });

            // 3. Serialize Runner A (active) + Runner B (waiting on nativeMailActionLock), then close queue:
            //    Runner B cancels immediately as HeldBeforeStart, while drain joins Runner A cleanly.
            var activeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? activeRunner = null;
            Task<NativeMailAttemptResult>? activeResult = null;
            Task<NativeMailAttemptResult>? queuedResult = null;

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Func<Task> actionA = async () =>
                {
                    activeStarted.TrySetResult(true);
                    await activeGate.Task.ConfigureAwait(false);
                };

                object?[] argsA = [actionA, "Active runner", null, null, null, false];
                Assert.True((bool)queueMethod.Invoke(vm, argsA)!);
                activeRunner = (Task)argsA[3]!;
                activeResult = (Task<NativeMailAttemptResult>)argsA[4]!;
                return true;
            });

            await activeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Func<Task> actionB = () => Task.CompletedTask;
                object?[] argsB = [actionB, "Queued waiter", null, null, null, false];
                Assert.True((bool)queueMethod.Invoke(vm, argsB)!);
                queuedResult = (Task<NativeMailAttemptResult>)argsB[4]!;
                return true;
            });

            // Close queue: repeated idempotent Close must also tolerate disposal without throwing ObjectDisposedException.
            var drainHolder = await TestLiveUiDispatcher.InvokeAsync(() => ((Task)closeMethod.Invoke(vm, null)!, true));
            var drainTask = drainHolder.Item1;
            var queuedAttempt = await queuedResult!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(NativeMailAttemptDisposition.HeldBeforeStart, queuedAttempt.Disposition);
            Assert.False(queuedAttempt.MayHaveStarted);
            Assert.False(drainTask.IsCompleted);

            activeGate.TrySetResult(true);
            await drainTask.WaitAsync(TimeSpan.FromSeconds(10));
            var activeAttempt = await activeResult!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(NativeMailAttemptDisposition.HandlerReturned, activeAttempt.Disposition);
            Assert.True(activeRunner!.IsCompletedSuccessfully);

            var rulesAttempt = await vm.WaitForLatestNativeRulesAttemptAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(NativeRulesAttemptDisposition.None, rulesAttempt.Disposition);
        }
        finally
        {
            faultGate.TrySetResult(true);
            activeGate.TrySetResult(true);
            await DisposeUiTestAsync(vm, services, root);
        }
    }

    // L3314: Stage C CMP-002 exact-owner transactional Search/source/folder/All Mail/Return publication
    // and suppression-exit recovery settle cleanly onto reentrant Folder C without stale rows from A or B.
    [Fact]
    public async Task Stage_c_reentrant_folder_and_all_mail_return_transitions_remain_exact_owner_transactional_L3314()
    {
        var root = CreateWorkspaceScratchDir("w46-stage-c");
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            await SeedProvisionedImapAccountAsync(
                services,
                store,
                "acct-w46-sc",
                extraFolders:
                [
                    ("archive", WellKnownFolder.Archive, "Archive"),
                    ("project", WellKnownFolder.Custom, "Project"),
                    ("allmail", WellKnownFolder.AllMail, "[Gmail]/All Mail")
                ],
                messages:
                [
                    ("msg-sc-inbox", "inbox", "StageC Inbox Target", "inbox@example.com"),
                    ("msg-sc-archive", "archive", "StageC Archive Target", "archive@example.com"),
                    ("msg-sc-project", "project", "StageC Project Target", "project@example.com")
                ]);
            await MarkOnboardingCompletedAsync(services);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.MailLoading.IsReady &&
                vm.Accounts.Any(a => a.Id == "acct-w46-sc"));
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-w46-sc");
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.MailLoading.IsReady &&
                vm.SelectedAccount?.Id == "acct-w46-sc" &&
                vm.Messages.Any(m => m.Id == "msg-sc-inbox") &&
                vm.Folders.Any(f => f.Id == "acct-w46-sc-project"));

            // 1. Folder A -> Folder B while Messages.CollectionChanged reentrantly selects Folder C:
            //    suppression-exit recovery settles exclusively onto Folder C with zero Folder A/B leaks.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var archiveFolder = Assert.Single(vm.Folders, f => f.Id == "acct-w46-sc-archive");
                var projectFolder = Assert.Single(vm.Folders, f => f.Id == "acct-w46-sc-project");
                var reentered = false;
                void OnMessagesClearing(object? _, NotifyCollectionChangedEventArgs e)
                {
                    if (!reentered && e.Action == NotifyCollectionChangedAction.Reset)
                    {
                        reentered = true;
                        vm.Messages.CollectionChanged -= OnMessagesClearing;
                        vm.SelectedFolder = projectFolder;
                    }
                }

                vm.Messages.CollectionChanged += OnMessagesClearing;
                vm.SelectedFolder = archiveFolder;
                Assert.True(reentered);
                return true;
            });

            await WaitUntilAsync(vm, () =>
                vm.MailLoading.IsReady &&
                vm.SelectedFolder?.Id == "acct-w46-sc-project" &&
                vm.Messages.Count == 1 &&
                vm.Messages[0].Id == "msg-sc-project" &&
                vm.SelectedMessageDetail.MessageId == "msg-sc-project");

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var row = Assert.Single(vm.Messages);
                Assert.Equal("msg-sc-project", row.Id);
                Assert.Equal("StageC Project Target", vm.SelectedMessage?.Subject);
                Assert.True(vm.SelectedMessageDetail.HasUsableProjection);
                return true;
            });

            // 2. Transactional Search -> ShowAllMailCommand -> RestorePreviousMailViewCommand preserves search & folder.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedFolder = Assert.Single(vm.Folders, f => f.Id == "acct-w46-sc-inbox");
                return true;
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.SelectedFolder?.Id == "acct-w46-sc-inbox");

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SearchText = "StageC";
                return vm.RefreshCommand.ExecuteAsync(null);
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Messages.Any(m => m.Id == "msg-sc-inbox"));

            await TestLiveUiDispatcher.InvokeAsync(() => vm.ShowAllMailCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () => vm.IsAllMailScopeSelected && vm.CanRestorePreviousMailView && vm.MailLoading.IsReady);
            Assert.Equal(string.Empty, await TestLiveUiDispatcher.InvokeAsync(() => vm.SearchText));

            await TestLiveUiDispatcher.InvokeAsync(() => vm.RestorePreviousMailViewCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () =>
                !vm.IsAllMailScopeSelected &&
                !vm.CanRestorePreviousMailView &&
                vm.MailLoading.IsReady &&
                vm.SelectedFolder?.Id == "acct-w46-sc-inbox");
            Assert.Equal("StageC", await TestLiveUiDispatcher.InvokeAsync(() => vm.SearchText));
        }
        finally
        {
            await DisposeUiTestAsync(vm, services, root);
        }
    }

    private static async Task SeedProvisionedImapAccountAsync(
        ServiceProvider services,
        ILocalMailStore store,
        string accountId,
        (string Suffix, WellKnownFolder Kind, string Name)[]? extraFolders = null,
        (string Id, string Name)[]? labels = null,
        (string Id, string FolderSuffix, string Subject, string From)[]? messages = null)
    {
        var config = services.GetRequiredService<AccountConfigurationStore>();
        await using (var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
        {
            var identity = new MailIdentity($"{accountId}:primary", accountId, $"{accountId}@example.com", "Wave46 Owner", null);
            var draft = new StoredImapSmtpAccount(
                accountId, "Wave46 Owner", $"{accountId}@example.com", "custom-imap-smtp",
                "imap.example.test", 993, MailTransportSecurity.SslTls,
                "smtp.example.test", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.BasicPassword, $"{accountId}@example.com", $"secret-{accountId}", 100, true)
            {
                Identities = [identity],
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var prov = await config.BeginImapProvisioningAsync(draft, lease, CancellationToken.None);
            await config.SaveAsync(prov.Account, CancellationToken.None, lease);
            await store.UpsertAccountAsync(
                new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = prov.Account.AccountIncarnationId
                },
                CancellationToken.None);
        }

        var folderList = new List<MailFolder>
        {
            new($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
        };
        if (extraFolders is not null)
        {
            foreach (var (suffix, kind, name) in extraFolders)
            {
                var path = kind == WellKnownFolder.AllMail ? "[Gmail]/All Mail" : name;
                folderList.Add(new MailFolder($"{accountId}-{suffix}", accountId, name, kind, path, 0, 0));
            }
        }
        await store.UpsertFoldersAsync(folderList, CancellationToken.None);

        if (labels is not null && labels.Length > 0)
        {
            await store.UpsertLabelsAsync(
                labels.Select(l => new MailLabel(l.Id, accountId, l.Name, "#B54028", l.Name)).ToArray(),
                CancellationToken.None);
        }

        if (messages is not null)
        {
            var index = 0;
            foreach (var (id, folderSuffix, subject, from) in messages)
            {
                index++;
                await store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary(
                            id, accountId, $"{accountId}-{folderSuffix}", from, [$"{accountId}@example.com"], [],
                            subject, $"Body {subject}", DateTimeOffset.UtcNow.AddMinutes(-index),
                            IsRead: false, IsFlagged: false, HasAttachments: false, $"t-{id}", $"50{index}"),
                        $"Body {subject}", $"<p>Body {subject}</p>", [], [], false),
                    null,
                    CancellationToken.None);
            }
        }
    }

    private static Task MarkOnboardingCompletedAsync(ServiceProvider services) =>
        services.GetRequiredService<OnboardingStateStore>().SaveAsync(
            new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
            CancellationToken.None);

    private static async Task WaitUntilAsync(MainWindowViewModel vm, Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(condition)) return;
            await Task.Delay(25);
        }
        var diag = await TestLiveUiDispatcher.InvokeAsync(() =>
            $"Timed out waiting for Wave46 UI test condition. Account={vm.SelectedAccount?.Id ?? "<null>"}, " +
            $"Folder={vm.SelectedFolder?.Id ?? "<null>"}, Messages={vm.Messages.Count}, " +
            $"Loading={vm.MailLoading.State}:{vm.MailLoading.Detail}, Status={vm.StatusText}");
        Assert.True(await TestLiveUiDispatcher.InvokeAsync(condition), diag);
    }

    private static string CreateWorkspaceScratchDir(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w46-scratch", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task DisposeUiTestAsync(MainWindowViewModel? vm, ServiceProvider? services, string root)
    {
        if (vm is not null)
        {
            await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
        }
        if (services is not null)
        {
            await services.DisposeAsync();
        }
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        catch
        {
        }
    }
}
