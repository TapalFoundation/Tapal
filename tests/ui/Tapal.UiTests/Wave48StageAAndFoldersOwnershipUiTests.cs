// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using System.Collections.Specialized;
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

[CollectionDefinition("TapalWave48UiSequential", DisableParallelization = true)]
public sealed class TapalWave48UiSequentialCollection;

[Collection("TapalWave48UiSequential")]
public sealed class Wave48StageAAndFoldersOwnershipUiTests
{
    static Wave48StageAAndFoldersOwnershipUiTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1301: Folders is exposed as ReadOnlyObservableCollection<FolderNodeViewModel>,
    // rejecting external mutations while projecting cleanly through TryPublishFolderProjection, and
    // Cleaning Assistant surfaces refresh-to-confirm when post-cleanup LoadFoldersAndMessagesAsync fails.
    [Fact]
    public async Task Folders_property_is_read_only_and_cleanup_reports_unconfirmed_view_on_folder_refresh_failure_L1301()
    {
        var failNextListFolders = false;

        await using var fixture = await Wave48UiFixture.CreateAsync(
            onListFoldersAsync: (inner, accountId, ct) =>
            {
                if (failNextListFolders)
                {
                    failNextListFolders = false;
                    return Task.FromException<IReadOnlyList<MailFolder>>(
                        new IOException("Simulated post-cleanup folder refresh failure."));
                }

                return inner.ListFoldersAsync(accountId, ct);
            });

        await fixture.SeedAccountAsync("acct-w48-clean", includeArchive: true, includeTrash: true);
        await fixture.SeedMessageAsync(
            "acct-w48-clean",
            "msg-clean-1",
            "News <news@promo.test>",
            "Weekly deals #1",
            "Unsubscribe from deals #1.",
            DateTimeOffset.UtcNow.AddMinutes(-2),
            extraHeaders: "List-Unsubscribe: <mailto:unsub@promo.test>\r\n");
        await fixture.SeedMessageAsync(
            "acct-w48-clean",
            "msg-clean-2",
            "News <news@promo.test>",
            "Weekly deals #2",
            "Unsubscribe from deals #2.",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            extraHeaders: "List-Unsubscribe: <mailto:unsub@promo.test>\r\n");

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady,
            "Initial L1301 mail workspace did not settle.");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            var readOnlyFolders = Assert.IsType<ReadOnlyObservableCollection<FolderNodeViewModel>>(vm.Folders);
            IList<FolderNodeViewModel> asList = readOnlyFolders;
            Assert.NotEmpty(asList);
            var existing = asList[0];
            Assert.Throws<NotSupportedException>(() => asList.Clear());
            Assert.Throws<NotSupportedException>(() => asList.Add(existing));
        });

        await fixture.RunOnDispatcherSyncAsync(() => vm.OpenCleaningWorkspaceCommand.Execute(null));
        await fixture.RunOnDispatcherAsync(() => vm.RefreshCleaningAssistantCommand.ExecuteAsync(null));
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.CleaningLoading.IsReady && vm.CleaningGroups.Count > 0,
            "Cleaning scan did not produce groups for seeded promotional mail.");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.AuditLog.CollectionChanged += (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Add &&
                    args.NewItems is not null &&
                    args.NewItems.OfType<AuditLogEntryViewModel>().Any(e => e.Action == "Cleaning Assistant applied"))
                {
                    failNextListFolders = true;
                }
            };

            var group = vm.CleaningGroups.First(g =>
                !string.Equals(g.Risk, nameof(CleaningRiskLevel.High), StringComparison.OrdinalIgnoreCase));
            vm.SelectedCleaningGroup = group;
            var action = vm.CleaningActionOptions.First(a =>
                a.ActionKey is "trash" or "junk" or "archive");
            vm.SelectedCleaningAction = action;
        });

        await fixture.RunOnDispatcherAsync(() => vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        if (await fixture.InvokeOnDispatcherAsync(() => vm.IsCleaningActionConfirmationOpen))
        {
            await fixture.RunOnDispatcherAsync(() => vm.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));
        }

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.CleaningLoading.IsReady &&
                  vm.CleaningAssistantPreview.Contains("Refresh mail to confirm the updated view.", StringComparison.Ordinal),
            () => $"Cleaning Assistant did not surface refresh-to-confirm warning. Preview='{vm.CleaningAssistantPreview}'");
    }

    // Requirement L1059: Remote sender trust holds automatic image loading and publishes a truthful hold
    // status when ReloadSenderPreferencesAsync cannot confirm updated sender settings after write.
    [Fact]
    public async Task Remote_content_trust_holds_images_when_sender_preference_reload_cannot_be_confirmed_L1059()
    {
        var armReloadKeyFault = false;

        await using var fixture = await Wave48UiFixture.CreateAsync(
            onSecretReadAsync: (name, ct, innerRead) =>
            {
                if (armReloadKeyFault && string.Equals(name, "tapal.sender-preferences.key.v1", StringComparison.Ordinal))
                {
                    return Task.FromException<string?>(
                        new InvalidOperationException("Simulated keyring fault on sender-preference reload."));
                }

                return innerRead(ct);
            });

        await fixture.SeedAccountAsync("acct-w48-remote", includeArchive: false, includeTrash: false);
        await fixture.SeedMessageAsync(
            "acct-w48-remote",
            "msg-remote-1",
            "sender@images.example.test",
            "Remote image test",
            "Body with remote image.",
            DateTimeOffset.UtcNow,
            htmlBody: "<p>Check image: <img src=\"https://img.example.test/pixel.png\" alt=\"pixel\" /></p>");

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts &&
                  vm.MailLoading.IsReady &&
                  vm.SelectedMessageDetail.MessageId == "msg-remote-1" &&
                  vm.SelectedMessageDetail.HasRemoteImages &&
                  vm.CanTrustSelectedRemoteContentSender,
            "Initial L1059 remote-image message did not settle.");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.True(vm.BlockRemoteContent);
            vm.AuditLog.CollectionChanged += (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Add &&
                    args.NewItems is not null &&
                    args.NewItems.OfType<AuditLogEntryViewModel>().Any(e => e.Action == "Remote image sender trust saved"))
                {
                    armReloadKeyFault = true;
                }
            };
        });

        await fixture.RunOnDispatcherAsync(() => vm.TrustSelectedRemoteContentSenderCommand.ExecuteAsync(null));
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.StatusText.Contains(
                "Sender preference changed, but updated sender settings could not be confirmed. Refresh before loading images.",
                StringComparison.Ordinal),
            () => $"Remote trust hold status was not published. StatusText='{vm.StatusText}'");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.True(vm.SelectedMessageDetail.RemoteImages.All(img => !img.HasImage && !img.IsLoading));
            armReloadKeyFault = false;
        });

        await fixture.RunOnDispatcherAsync(() => vm.RefreshSenderSettingsCommand.ExecuteAsync(null));
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.IsSelectedSenderRemoteContentTrusted,
            "Sender settings reload did not recover after clearing fault.");
    }

    // Requirement L1046: Selected-storage reader ownership rejects delayed/stale msg-1 snapshot completion
    // when msg-2 is already selected and verified, preserving msg-2 detail intact.
    [Fact]
    public async Task A2_selected_storage_owner_rejects_stale_reader_and_preserves_current_detail_incarnation_L1046()
    {
        var msg1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMsg1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseMsg1 = false;

        await using var fixture = await Wave48UiFixture.CreateAsync(
            onReadSnapshotAsync: async (inner, accountId, messageId, incarnationToken, maxBytes, ct) =>
            {
                var snap = await inner.ReadSelectedMessageSnapshotAsync(accountId, messageId, incarnationToken, maxBytes, CancellationToken.None);
                if (pauseMsg1 && messageId == "msg-reader-1")
                {
                    pauseMsg1 = false;
                    msg1Entered.TrySetResult();
                    await releaseMsg1.Task;
                }

                return snap;
            });

        await fixture.SeedAccountAsync("acct-w48-reader", includeArchive: true, includeTrash: false);
        await fixture.SeedMessageAsync("acct-w48-reader", "msg-reader-initial", "init@example.test", "Initial Message", "Initial body", DateTimeOffset.UtcNow);
        await fixture.SeedMessageAsync("acct-w48-reader", "msg-reader-1", "one@example.test", "Older Message 1", "Body 1", DateTimeOffset.UtcNow.AddMinutes(-5));
        await fixture.SeedMessageAsync("acct-w48-reader", "msg-reader-2", "two@example.test", "Newest Message 2", "Body 2", DateTimeOffset.UtcNow, folderId: "acct-w48-reader-archive");

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady && vm.Messages.Count == 2,
            "Initial L1046 two-message list did not load.");

        pauseMsg1 = true;
        try
        {
            var row1 = await fixture.InvokeOnDispatcherAsync(() => Assert.Single(vm.Messages, m => m.Id == "msg-reader-1"));
            var archiveFolder = await fixture.InvokeOnDispatcherAsync(() => Assert.Single(vm.Folders, f => f.Kind == WellKnownFolder.Archive));

            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedMessage = row1);
            await msg1Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // While msg-1 reader is paused in flight, switch folder to Archive so msg-reader-2 verifies via page projection.
            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedFolder = archiveFolder);
            await fixture.WaitUntilOnDispatcherAsync(
                () => vm.MailLoading.IsReady &&
                      vm.SelectedMessage?.Id == "msg-reader-2" &&
                      vm.SelectedMessageDetail.MessageId == "msg-reader-2" &&
                      vm.SelectedMessageDetail.HasUsableProjection,
                "Replacement msg-reader-2 did not verify cleanly.");

            // Release stale msg-1 snapshot completion and verify it does not overwrite msg-2 detail.
            releaseMsg1.TrySetResult();
            await Task.Delay(150);
        }
        finally
        {
            pauseMsg1 = false;
            releaseMsg1.TrySetResult();
        }

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.Equal("msg-reader-2", vm.SelectedMessage?.Id);
            Assert.Equal("msg-reader-2", vm.SelectedMessageDetail.MessageId);
            Assert.True(vm.SelectedMessageDetail.HasUsableProjection);
            Assert.Equal("Newest Message 2", vm.SelectedMessageDetail.Subject);
            Assert.Equal(vm.SelectedMessage!.Summary.LocalIncarnationToken, vm.SelectedMessageDetail.LocalIncarnationToken);
        });
    }

    // Requirement L1032: A2 status publication never claims verified detail on failed reader snapshots
    // and never lets superseded account status writes overwrite a newer verified Ready account.
    [Fact]
    public async Task A2_status_publication_publishes_ready_only_for_verified_current_reader_and_keeps_held_truthful_L1032()
    {
        var acct1ListEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAcct1List = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseAcct1List = false;
        var failAcct1Snapshot = true;

        await using var fixture = await Wave48UiFixture.CreateAsync(
            onListMessagesAsync: async (inner, accountId, folderId, page, ct) =>
            {
                var result = await inner.ListMessagesAsync(accountId, folderId, page, CancellationToken.None);
                if (pauseAcct1List && string.Equals(accountId, "acct-w48-st-1", StringComparison.Ordinal))
                {
                    pauseAcct1List = false;
                    acct1ListEntered.TrySetResult();
                    await releaseAcct1List.Task;
                }

                return result;
            },
            onReadSnapshotAsync: (inner, accountId, messageId, incarnationToken, maxBytes, ct) =>
            {
                if (failAcct1Snapshot && messageId == "msg-st-broken")
                {
                    return Task.FromException<MailReaderSnapshot?>(
                        new InvalidDataException("Simulated snapshot verification fault."));
                }

                return inner.ReadSelectedMessageSnapshotAsync(accountId, messageId, incarnationToken, maxBytes, ct);
            });

        await fixture.SeedAccountAsync("acct-w48-st-1", includeArchive: false, includeTrash: false);
        await fixture.SeedAccountAsync("acct-w48-st-2", includeArchive: false, includeTrash: false);
        await fixture.SeedMessageAsync("acct-w48-st-1", "msg-st-broken", "broken@example.test", "Unverified Subject", "Body broken", DateTimeOffset.UtcNow);
        await fixture.SeedMessageAsync("acct-w48-st-2", "msg-st-good", "good@example.test", "Verified Subject", "Body good", DateTimeOffset.UtcNow);

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts,
            "Accounts did not initialize for L1032.");

        var acct1 = await fixture.InvokeOnDispatcherAsync(() =>
            vm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-st-1"));
        var acct2 = await fixture.InvokeOnDispatcherAsync(() =>
            vm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-st-2"));

        // Part 1: Failed snapshot leaves reader held/unverified truthfully rather than exposing usable content.
        await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acct1);
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.SelectedAccount?.Id == "acct-w48-st-1" &&
                  vm.MailLoading.IsError &&
                  vm.MailLoading.Detail.Contains("selected reader could not be verified", StringComparison.OrdinalIgnoreCase) &&
                  vm.SelectedMessageReminderStatus.Contains("could not be verified", StringComparison.OrdinalIgnoreCase),
            () => $"Held unverified reader status not reported. MailDetail='{vm.MailLoading.Detail}', ReminderStatus='{vm.SelectedMessageReminderStatus}'");
        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.False(vm.MailLoading.IsReady);
            Assert.True(vm.MailLoading.IsError);
            Assert.Null(vm.SelectedMessage);
            Assert.Null(vm.VisibleSelectedMessage);
            Assert.False(vm.SelectedMessageDetail.HasUsableProjection);
        });

        // Part 2: Superseded account-1 window completion does not overwrite verified Ready account-2.
        failAcct1Snapshot = false;
        await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acct2);
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedMessageDetail.MessageId == "msg-st-good",
            "Account 2 did not reach initial Ready state.");

        pauseAcct1List = true;
        try
        {
            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acct1);
            await acct1ListEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acct2);
            await fixture.WaitUntilOnDispatcherAsync(
                () => vm.MailLoading.IsReady &&
                      vm.SelectedAccount?.Id == "acct-w48-st-2" &&
                      vm.SelectedMessageDetail.MessageId == "msg-st-good" &&
                      vm.SelectedMessageDetail.HasUsableProjection,
                "Account 2 did not recover Ready state cleanly.");

            releaseAcct1List.TrySetResult();
            await Task.Delay(150);
        }
        finally
        {
            pauseAcct1List = false;
            releaseAcct1List.TrySetResult();
        }

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.True(vm.MailLoading.IsReady);
            Assert.Equal("acct-w48-st-2", vm.SelectedAccount?.Id);
            Assert.Equal("msg-st-good", vm.SelectedMessage?.Id);
            Assert.Equal("msg-st-good", vm.SelectedMessageDetail.MessageId);
        });
    }

    // Requirement L1101: Account-dependent identity save commits acct-a safely without overwriting acct-b
    // on switch, and superseded Files searches discard stale acct-a attachment results and settle close cleanly.
    [Fact]
    public async Task Account_dependent_cancellation_and_launch_ownership_fences_identity_save_and_files_search_L1101()
    {
        var listAccountsPauseArmed = false;
        var listAccountsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseListAccounts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var fixture = await Wave48UiFixture.CreateAsync(
            onListAccountsAsync: async (inner, ct) =>
            {
                var result = await inner.ListAccountsAsync(CancellationToken.None);
                if (listAccountsPauseArmed)
                {
                    listAccountsPauseArmed = false;
                    listAccountsEntered.TrySetResult();
                    await releaseListAccounts.Task;
                }

                return result;
            });

        await fixture.SeedAccountAsync("acct-w48-id-a", includeArchive: false, includeTrash: false);
        await fixture.SeedAccountAsync("acct-w48-id-b", includeArchive: false, includeTrash: false);
        await fixture.OpenMailWorkspaceAndWaitReadyAsync();

        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts && vm.MailLoading.IsReady,
            "Workspace did not settle for L1101.");

        var acctA = await fixture.InvokeOnDispatcherAsync(() =>
            vm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-id-a"));
        var acctB = await fixture.InvokeOnDispatcherAsync(() =>
            vm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-id-b"));

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.SelectedAccount = acctA;
            vm.OpenSettingsCompanionCommand.Execute(null);
            vm.ShowSettingsSectionCommand.Execute("accounts");
        });
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady &&
                  vm.SelectedAccount?.Id == "acct-w48-id-a" &&
                  vm.CanSaveIdentitySettings &&
                  !string.IsNullOrWhiteSpace(vm.ClientSettings.RecipientIdentityId),
            "Account A identity settings did not become save-ready.");
        await Task.Delay(350);
        await fixture.RunOnDispatcherSyncAsync(() => { });
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.CanSaveIdentitySettings,
            "Identity save readiness unsettled.");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.ClientSettings.SignatureHtml = "<p>Wave 48 Signature A</p>";
        });

        // First click opens recipient-defaults preview; second click executes Save and pauses post-commit ListAccountsAsync.
        await fixture.RunOnDispatcherAsync(() => vm.SaveIdentitySettingsCommand.ExecuteAsync(null));
        Assert.True(await fixture.InvokeOnDispatcherAsync(() => vm.IsIdentityDefaultsReviewOpen));

        listAccountsPauseArmed = true;
        try
        {
            var secondSaveTask = await fixture.InvokeOnDispatcherAsync(() => vm.SaveIdentitySettingsCommand.ExecuteAsync(null));
            var winner = await Task.WhenAny(listAccountsEntered.Task, secondSaveTask, Task.Delay(TimeSpan.FromSeconds(25)));
            Assert.True(
                listAccountsEntered.Task.IsCompleted,
                $"Expected ListAccountsAsync pause; winner={(ReferenceEquals(winner, secondSaveTask) ? $"secondSaveTask:{secondSaveTask.Status}" : "timeout")}, StatusText='{vm.StatusText}', ReviewOpen={vm.IsIdentityDefaultsReviewOpen}, MailReady={vm.MailLoading.IsReady}");

            // While acct-a save post-commit tail is paused, attempting to switch to acct-b holds SelectedAccount on acct-a
            // and increments settingsIdentityContextRevision to fence the stale post-commit UI tail.
            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctB);
            releaseListAccounts.TrySetResult();
            await secondSaveTask.WaitAsync(TimeSpan.FromSeconds(25));
        }
        finally
        {
            listAccountsPauseArmed = false;
            releaseListAccounts.TrySetResult();
        }

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.CanSaveIdentitySettings,
            "Identity save state did not settle after switch attempt.");

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.Equal("acct-w48-id-a", vm.SelectedAccount?.Id);
            Assert.False(string.IsNullOrWhiteSpace(vm.SettingsIdentityRecoveryStatus));
        });

        // Persisted config for acct-a kept the committed signature; acct-b remained untouched.
        var configStore = fixture.Services.GetRequiredService<AccountConfigurationStore>();
        var configured = await configStore.ListAsync(CancellationToken.None);
        var savedA = configured.Single(a => a.AccountId == "acct-w48-id-a");
        Assert.Equal("<p>Wave 48 Signature A</p>", savedA.Identities![0].SignatureHtml);
        var savedB = configured.Single(a => a.AccountId == "acct-w48-id-b");
        Assert.Null(savedB.Identities![0].SignatureHtml);

        // Part 2: Files search for acct-a superseded by acct-b search rejects stale-a.pdf on a fresh clean fixture.
        var filesSearchPauseArmed = false;
        var filesSearchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFilesSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var filesFixture = await Wave48UiFixture.CreateAsync(
            onSearchAttachmentsAsync: async (inner, query, page, ct) =>
            {
                if (filesSearchPauseArmed && string.Equals(query.Query, "acct-a-filter", StringComparison.Ordinal))
                {
                    filesSearchPauseArmed = false;
                    filesSearchEntered.TrySetResult();
                    await releaseFilesSearch.Task;
                    var staleAttachment = new AttachmentMetadata(
                        "att-stale-a",
                        "stale-a.pdf",
                        "application/pdf",
                        128,
                        new string('0', 64),
                        "parts/stale.pdf");
                    var staleItem = new AttachmentMemoryItem(
                        staleAttachment, "msg-stale-a", "acct-w48-id-a", "acct-w48-id-a",
                        "acct-w48-id-a@example.test", true, "Stale A", "sender@a.test",
                        DateTimeOffset.UtcNow, 1, true);
                    return new PageResult<AttachmentMemoryItem>([staleItem], 0, page.Limit, 1, false);
                }

                return await inner.SearchAttachmentsAsync(query, page, ct);
            });

        await filesFixture.SeedAccountAsync("acct-w48-id-a", includeArchive: false, includeTrash: false);
        await filesFixture.SeedAccountAsync("acct-w48-id-b", includeArchive: false, includeTrash: false);
        await filesFixture.OpenMailWorkspaceAndWaitReadyAsync();

        var filesVm = filesFixture.ViewModel;
        await filesFixture.WaitUntilOnDispatcherAsync(
            () => filesVm.HasRealAccounts && filesVm.MailLoading.IsReady,
            "Files fixture workspace did not settle for L1101.");

        var filesAcctA = await filesFixture.InvokeOnDispatcherAsync(() =>
            filesVm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-id-a"));
        var filesAcctB = await filesFixture.InvokeOnDispatcherAsync(() =>
            filesVm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-id-b"));

        var hostWitness = new object();
        await filesFixture.RunOnDispatcherSyncAsync(() =>
        {
            filesVm.ObserveFilesHostPresentation(hostWitness, () => true);
            filesVm.SelectedAccount = filesAcctA;
        });
        await filesFixture.WaitUntilOnDispatcherAsync(
            () => filesVm.SelectedAccount?.Id == "acct-w48-id-a" && filesVm.MailLoading.IsReady,
            "Account A did not settle on files fixture for L1101.");

        try
        {
            await filesFixture.RunOnDispatcherSyncAsync(() => filesVm.OpenFilesCompanionCommand.Execute(null));
            await filesFixture.RunOnDispatcherAsync(() => filesVm.WaitForCompanionLoadAsync());
            await filesFixture.RunOnDispatcherSyncAsync(() =>
            {
                filesVm.IsAttachmentMemoryCurrentAccountOnly = true;
                filesVm.AttachmentMemorySearchText = "acct-a-filter";
            });

            filesSearchPauseArmed = true;
            try
            {
                var firstFilesTask = await filesFixture.InvokeOnDispatcherAsync(() => filesVm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await filesSearchEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await filesFixture.RunOnDispatcherSyncAsync(() =>
                {
                    filesVm.SelectedAccount = filesAcctB;
                    filesVm.AttachmentMemorySearchText = "acct-b-filter";
                });
                await filesFixture.RunOnDispatcherAsync(() => filesVm.SearchAttachmentMemoryCommand.ExecuteAsync(null));

                releaseFilesSearch.TrySetResult();
                await firstFilesTask.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(100);
            }
            finally
            {
                filesSearchPauseArmed = false;
                releaseFilesSearch.TrySetResult();
            }

            await filesFixture.RunOnDispatcherSyncAsync(() =>
            {
                Assert.Equal("acct-w48-id-b", filesVm.SelectedAccount?.Id);
                Assert.DoesNotContain(filesVm.AttachmentMemoryItems, item => item.Item.Attachment.FileName == "stale-a.pdf");
            });
        }
        finally
        {
            await filesFixture.RunOnDispatcherSyncAsync(() => filesVm.RetireFilesHostPresentation(hostWitness));
        }
    }

    // Requirement L1030: Stage A account-selection reentry and async window cancellation keep only the
    // newest account's folders, messages, and reader detail without stale acct-a leakage.
    [Fact]
    public async Task StageA_account_selection_reentry_and_cancellation_preserves_newest_account_and_content_ownership_L1030()
    {
        var acctAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAcctA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseAcctA = false;

        await using var fixture = await Wave48UiFixture.CreateAsync(
            onListMessagesAsync: async (inner, accountId, folderId, page, ct) =>
            {
                var window = await inner.ListMessagesAsync(accountId, folderId, page, CancellationToken.None);
                if (pauseAcctA && string.Equals(accountId, "acct-w48-stg-a", StringComparison.Ordinal))
                {
                    pauseAcctA = false;
                    acctAEntered.TrySetResult();
                    await releaseAcctA.Task;
                }

                return window;
            });

        await fixture.SeedAccountAsync("acct-w48-stg-a", includeArchive: true, includeTrash: false);
        await fixture.SeedAccountAsync("acct-w48-stg-b", includeArchive: false, includeTrash: true);
        await fixture.SeedMessageAsync("acct-w48-stg-a", "msg-stg-a1", "a@example.test", "Stage A Subject A", "Body A", DateTimeOffset.UtcNow);
        await fixture.SeedMessageAsync("acct-w48-stg-b", "msg-stg-b1", "b@example.test", "Stage A Subject B", "Body B", DateTimeOffset.UtcNow);

        await fixture.OpenMailWorkspaceAndWaitReadyAsync();
        var vm = fixture.ViewModel;
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.HasRealAccounts,
            "Accounts did not initialize for L1030.");

        var acctA = await fixture.InvokeOnDispatcherAsync(() =>
            vm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-stg-a"));
        var acctB = await fixture.InvokeOnDispatcherAsync(() =>
            vm.Accounts.Single(a => !a.IsUnified && a.Id == "acct-w48-stg-b"));

        await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctA);
        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedAccount?.Id == "acct-w48-stg-a" && vm.Messages.Any(m => m.Id == "msg-stg-a1"),
            "Account A initial Stage A load did not settle.");

        // Synchronous PropertyChanging reentry during acctA -> acctB -> acctA transition masks stale rows/detail.
        var reentrantRedirectDone = false;
        PropertyChangingEventHandler? handler = null;
        handler = (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedAccount) && !reentrantRedirectDone)
            {
                reentrantRedirectDone = true;
                Assert.Empty(vm.Messages);
                Assert.Null(vm.VisibleSelectedMessage);
            }
        };

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            vm.PropertyChanging += handler;
            try
            {
                vm.SelectedAccount = acctB;
            }
            finally
            {
                vm.PropertyChanging -= handler;
            }
        });
        Assert.True(reentrantRedirectDone);

        await fixture.WaitUntilOnDispatcherAsync(
            () => vm.MailLoading.IsReady && vm.SelectedAccount?.Id == "acct-w48-stg-b" && vm.Messages.Any(m => m.Id == "msg-stg-b1"),
            "Account B did not settle after PropertyChanging mask check.");

        // Async ListMessages pause on acctA superseded immediately by acctB.
        pauseAcctA = true;
        try
        {
            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctA);
            await acctAEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await fixture.RunOnDispatcherSyncAsync(() => vm.SelectedAccount = acctB);
            await fixture.WaitUntilOnDispatcherAsync(
                () => vm.MailLoading.IsReady &&
                      vm.SelectedAccount?.Id == "acct-w48-stg-b" &&
                      vm.Messages.Any(m => m.Id == "msg-stg-b1"),
                "Account B did not become Ready after superseding paused Account A.");

            releaseAcctA.TrySetResult();
            await Task.Delay(150);
        }
        finally
        {
            pauseAcctA = false;
            releaseAcctA.TrySetResult();
        }

        await fixture.RunOnDispatcherSyncAsync(() =>
        {
            Assert.Equal("acct-w48-stg-b", vm.SelectedAccount?.Id);
            Assert.NotEmpty(vm.Folders);
            Assert.All(vm.Folders, folder => Assert.Equal("acct-w48-stg-b", folder.AccountId));
            var msg = Assert.Single(vm.Messages);
            Assert.Equal("msg-stg-b1", msg.Id);
            Assert.Equal("acct-w48-stg-b", msg.AccountId);
            Assert.Equal("acct-w48-stg-b", vm.SelectedMessageDetail.AccountId);
            Assert.Equal("msg-stg-b1", vm.SelectedMessageDetail.MessageId);
        });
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

    public interface IWave48QueryProxy :
        IMailQueryService,
        IMailQueryWindowService,
        IMailSourceLifetimeVerificationService,
        IAccountSpecialFolderPolicyStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService
    {
    }

    private sealed class Wave48UiFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private int disposed;

        private Wave48UiFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            this.services = services;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services => services;
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task<Wave48UiFixture> CreateAsync(
            Func<IMailQueryService, CancellationToken, Task<IReadOnlyList<MailAccount>>>? onListAccountsAsync = null,
            Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFoldersAsync = null,
            Func<IMailQueryService, string, string, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListMessagesAsync = null,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindowAsync = null,
            Func<IMailQueryService, string, string, string, int, CancellationToken, Task<MailReaderSnapshot?>>? onReadSnapshotAsync = null,
            Func<IAttachmentMemoryService, AttachmentMemoryQuery, PageRequest, CancellationToken, Task<PageResult<AttachmentMemoryItem>>>? onSearchAttachmentsAsync = null,
            Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>>? onSecretReadAsync = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var root = Path.Combine(
                AppContext.BaseDirectory,
                ".w48-scratch",
                $"tapal-w48-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);

            var basePlatform = new LocalDevelopmentPlatformServices(root, false, false);
            IPlatformServices effectivePlatform = onSecretReadAsync is null
                ? basePlatform
                : PlatformInterceptorProxy.Wrap(
                    basePlatform,
                    SecretInterceptorProxy.Wrap(basePlatform.SecretStore, onSecretReadAsync));

            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: effectivePlatform,
                liveUiPresentationActor: true));

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);

            var proxy = QueryInterceptorProxy.Wrap(
                innerStore,
                onListAccountsAsync,
                onListFoldersAsync,
                onListMessagesAsync,
                onReadMailWindowAsync,
                onReadSnapshotAsync,
                onSearchAttachmentsAsync);
            var vm = await TestLiveUiDispatcher.InvokeAsync(() =>
                ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                    services,
                    (IMailQueryService)proxy,
                    (IAttachmentMemoryService)proxy,
                    (IBackgroundSyncCoordinator)new InstantSyncCoordinator()));

            return new Wave48UiFixture(root, services, vm);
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

        internal async Task SeedMessageAsync(
            string accountId,
            string messageId,
            string from,
            string subject,
            string body,
            DateTimeOffset date,
            bool isRead = false,
            string extraHeaders = "",
            string? htmlBody = null,
            string? folderId = null)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var resolvedFolderId = folderId ?? $"{accountId}-inbox";
            var summary = new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: resolvedFolderId,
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

            var effectiveHtml = htmlBody ?? $"<p>{body}</p>";
            await store.UpsertMessageAsync(
                new MailMessage(
                    summary,
                    body,
                    effectiveHtml,
                    [new MimePart("text/plain", null, Encoding.UTF8.GetByteCount(body), $"parts/{messageId}.txt")],
                    [],
                    IsBodyTruncated: false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            var rawMime = $"From: {from}\r\nTo: {accountId}@example.test\r\nSubject: {subject}\r\n{extraHeaders}\r\n{body}\r\n";
            await store.SaveRawMimeAsync(messageId, new MemoryStream(Encoding.UTF8.GetBytes(rawMime)), CancellationToken.None);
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

        internal async Task WaitUntilOnDispatcherAsync(Func<bool> predicate, Func<string> failureMessageFactory, int timeoutSeconds = 10)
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

            Assert.True(await InvokeOnDispatcherAsync(predicate), failureMessageFactory());
        }

        internal Task WaitUntilOnDispatcherAsync(Func<bool> predicate, string failureMessage, int timeoutSeconds = 10) =>
            WaitUntilOnDispatcherAsync(predicate, () => failureMessage, timeoutSeconds);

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

    private class QueryInterceptorProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailQueryService, CancellationToken, Task<IReadOnlyList<MailAccount>>>? onListAccountsAsync;
        private Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFoldersAsync;
        private Func<IMailQueryService, string, string, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListMessagesAsync;
        private Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindowAsync;
        private Func<IMailQueryService, string, string, string, int, CancellationToken, Task<MailReaderSnapshot?>>? onReadSnapshotAsync;
        private Func<IAttachmentMemoryService, AttachmentMemoryQuery, PageRequest, CancellationToken, Task<PageResult<AttachmentMemoryItem>>>? onSearchAttachmentsAsync;

        internal static IWave48QueryProxy Wrap(
            ILocalMailStore inner,
            Func<IMailQueryService, CancellationToken, Task<IReadOnlyList<MailAccount>>>? onListAccountsAsync,
            Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFoldersAsync,
            Func<IMailQueryService, string, string, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListMessagesAsync,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindowAsync,
            Func<IMailQueryService, string, string, string, int, CancellationToken, Task<MailReaderSnapshot?>>? onReadSnapshotAsync,
            Func<IAttachmentMemoryService, AttachmentMemoryQuery, PageRequest, CancellationToken, Task<PageResult<AttachmentMemoryItem>>>? onSearchAttachmentsAsync)
        {
            var proxy = Create<IWave48QueryProxy, QueryInterceptorProxy>();
            var state = (QueryInterceptorProxy)(object)proxy;
            state.inner = inner;
            state.onListAccountsAsync = onListAccountsAsync;
            state.onListFoldersAsync = onListFoldersAsync;
            state.onListMessagesAsync = onListMessagesAsync;
            state.onReadMailWindowAsync = onReadMailWindowAsync;
            state.onReadSnapshotAsync = onReadSnapshotAsync;
            state.onSearchAttachmentsAsync = onSearchAttachmentsAsync;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            if (targetMethod.Name == nameof(IMailQueryService.ListAccountsAsync) &&
                onListAccountsAsync is not null &&
                args is [CancellationToken acctCt])
            {
                return onListAccountsAsync(inner, acctCt);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ListFoldersAsync) &&
                onListFoldersAsync is not null &&
                args is [var acctObj, CancellationToken listCt])
            {
                return onListFoldersAsync(inner, (string?)acctObj, listCt);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ListMessagesAsync) &&
                onListMessagesAsync is not null &&
                args is [string listAcctId, string listFolderId, PageRequest listPage, CancellationToken listMsgCt])
            {
                return onListMessagesAsync(inner, listAcctId, listFolderId, listPage, listMsgCt);
            }

            if (targetMethod.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync) &&
                onReadMailWindowAsync is not null &&
                args is [MailQueryWindowRequest request, CancellationToken windowCt])
            {
                return onReadMailWindowAsync((IMailQueryWindowService)inner, request, windowCt);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ReadSelectedMessageSnapshotAsync) &&
                onReadSnapshotAsync is not null &&
                args is [string accountId, string messageId, string incarnationToken, int maxBytes, CancellationToken ct])
            {
                return onReadSnapshotAsync(inner, accountId, messageId, incarnationToken, maxBytes, ct);
            }

            if (targetMethod.Name == nameof(IAttachmentMemoryService.SearchAttachmentsAsync) &&
                onSearchAttachmentsAsync is not null &&
                args is [AttachmentMemoryQuery query, PageRequest page, CancellationToken searchCt])
            {
                return onSearchAttachmentsAsync((IAttachmentMemoryService)inner, query, page, searchCt);
            }

            if (targetMethod.Name == nameof(IAttachmentMemoryWindowService.SearchAttachmentWindowAsync) &&
                onSearchAttachmentsAsync is not null &&
                args is [AttachmentMemoryQuery winQuery, PageRequest winPage, var expectedWindow, CancellationToken winCt])
            {
                return SearchWindowViaAdapterAsync(winQuery, winPage, (AttachmentMemoryWindowReceipt?)expectedWindow, winCt);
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

        private async Task<AttachmentMemoryWindowPage> SearchWindowViaAdapterAsync(
            AttachmentMemoryQuery query,
            PageRequest page,
            AttachmentMemoryWindowReceipt? expectedWindow,
            CancellationToken cancellationToken)
        {
            var realPage = await ((IAttachmentMemoryWindowService)inner).SearchAttachmentWindowAsync(
                query, page, expectedWindow, CancellationToken.None);
            var intercepted = await onSearchAttachmentsAsync!((IAttachmentMemoryService)inner, query, page, cancellationToken);
            return new AttachmentMemoryWindowPage(intercepted, realPage.Receipt);
        }
    }

    private class SecretInterceptorProxy : DispatchProxy
    {
        private ISecretStore inner = null!;
        private Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>> onReadAsync = null!;

        internal static ISecretStore Wrap(
            ISecretStore inner,
            Func<string, CancellationToken, Func<CancellationToken, Task<string?>>, Task<string?>> onReadAsync)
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
}
