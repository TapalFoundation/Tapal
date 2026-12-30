// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave44CleaningRecoveryAndModesTests
{
    // Requirement L1587 (CA-CURRENT-11):
    // Multi-batch progress & recovery UI projects durable queue receipts across
    // Ready, Paused/retry, Review (conflict/cleanupHeld/unconfirmed), Cancelled, and Resolved,
    // supports Pause/Resume/Cancel replay controls, and reloads across full VM/app restart.
    [Fact]
    public async Task Cleaning_multi_batch_progress_and_recovery_ui_surfaces_all_states_across_restart_L1587()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-cleanrec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using (var fixture = await Wave44CleanActorFixture.CreateAsync(root, keepRoot: true))
            {
                await fixture.SeedAccountAsync("acct-w44-rec", MailProviderKind.ImapSmtp);
                await fixture.SeedMessagesAsync("acct-w44-rec", "newsletter@promo.example", "Weekly Digest Update", "Unsubscribe", count: 3);
                await fixture.InitializeAndOpenCleaningAsync();

                var vm = fixture.ViewModel;
                await fixture.OnActorTaskAsync(() => vm.RefreshCleaningAssistantCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() =>
                    vm.CleaningGroups.Any(g => g.EligibleCount > 0) &&
                    vm.MoveTargets.Any(t => t.FolderId == "acct-w44-rec-archive"));

                await fixture.OnActorAsync(() =>
                {
                    vm.SelectedCleaningGroup = vm.CleaningGroups.First(g => g.EligibleCount > 0 && !g.Id.StartsWith("review:", StringComparison.Ordinal));
                    vm.SelectedMoveTarget = vm.MoveTargets.First(t => t.FolderId == "acct-w44-rec-archive");
                    vm.SelectedCleaningAction = vm.CleaningActionOptions.First(a => a.ActionKey == "move");
                    return true;
                });

                await fixture.OnActorTaskAsync(() => vm.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
                Assert.True(await fixture.OnActorAsync(() => vm.IsCleaningActionConfirmationOpen));
                await fixture.OnActorTaskAsync(() => vm.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));

                // Live batch created -> Ready state visible with Cancel & Pause enabled.
                await fixture.WaitUntilOnActorAsync(() => vm.HasCleaningOperationBatches && vm.IsCleaningOperationReplayProgressVisible);
                var queued = await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None);
                Assert.Equal(3, queued.Count);

                // Transition op 0 -> Paused, op 1 -> Needs Review (Conflict), op 2 -> Completed (Resolved), then refresh VM.
                var now = DateTimeOffset.UtcNow;
                Assert.True(await fixture.Store.PauseOperationAsync(queued[0].Id, now, CancellationToken.None));
                var claimed = await fixture.Store.ClaimPendingOperationsAsync("acct-w44-rec", 2, "w44-lease", now, now.AddMinutes(5), CancellationToken.None);
                var claimForReview = claimed.FirstOrDefault(c => c.Id == queued[1].Id) ?? claimed[0];
                var claimForDone = claimed.FirstOrDefault(c => c.Id == queued[2].Id) ?? claimed[^1];
                Assert.True(await fixture.Store.MarkClaimedOperationConflictAsync(claimForReview.Id, "w44-lease", "Provider message moved concurrently.", now, CancellationToken.None));
                Assert.True(await fixture.Store.MarkClaimedOperationCompletedAsync(claimForDone.Id, "w44-lease", now, CancellationToken.None));

                // Also persist Cancelled + CleanupHeld/NeedsReview + Resolved batches so all 5 states appear across cards.
                var batchStore = fixture.Services.GetRequiredService<CleaningOperationBatchStore>();
                await batchStore.SaveAsync(
                    new CleaningOperationBatchRecord(
                        "batch-w44-cancelled",
                        now.AddMinutes(-30),
                        now.AddMinutes(-29),
                        "sender:cancelled",
                        "Cancelled Sender Group",
                        "archive",
                        "Archive",
                        CleaningOperationBatchState.Cancelled,
                        1,
                        0,
                        1,
                        0,
                        [new CleaningOperationBatchItem("msg-canc", "acct-w44-rec", "Archive", CleaningOperationItemState.Cancelled, "Cancelled by user.", null)])
                    {
                        SourceAccountIds = ["acct-w44-rec"]
                    },
                    CancellationToken.None);

                await batchStore.SaveAsync(
                    new CleaningOperationBatchRecord(
                        "batch-w44-review-held",
                        now.AddMinutes(-20),
                        now.AddMinutes(-19),
                        "sender:held",
                        "Cleanup Held Group",
                        "archive",
                        "Archive",
                        CleaningOperationBatchState.Partial,
                        2,
                        1,
                        0,
                        1,
                        [new CleaningOperationBatchItem("msg-held", "acct-w44-rec", "Archive", CleaningOperationItemState.Failed, "Review needed.", null)])
                    {
                        SourceAccountIds = ["acct-w44-rec"],
                        CleanupHeld = true,
                        UnconfirmedCount = 1
                    },
                    CancellationToken.None);

                await batchStore.SaveAsync(
                    new CleaningOperationBatchRecord(
                        "batch-w44-resolved",
                        now.AddMinutes(-10),
                        now.AddMinutes(-9),
                        "sender:resolved",
                        "Resolved Local Group",
                        "mark-read",
                        "Mark read",
                        CleaningOperationBatchState.Completed,
                        1,
                        1,
                        0,
                        0,
                        [new CleaningOperationBatchItem("msg-done", "acct-w44-rec", "Mark read", CleaningOperationItemState.CompletedLocalOnly, "Applied locally.", null)])
                    {
                        SourceAccountIds = ["acct-w44-rec"]
                    },
                    CancellationToken.None);

                await fixture.OnActorTaskAsync(() => vm.RefreshCleaningAssistantCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => vm.CleaningOperationBatches.Count == 4 && vm.IsCleaningReplayResumeAvailable);

                await fixture.OnActorAsync(() =>
                {
                    Assert.Contains(vm.CleaningOperationBatches, b => b.Id == "batch-w44-cancelled" && b.StateLabel == "Cancelled");
                    Assert.Contains(vm.CleaningOperationBatches, b => b.Id == "batch-w44-review-held" && b.StateLabel == "Needs review" && b.IsWarning);
                    Assert.Contains(vm.CleaningOperationBatches, b => b.Id == "batch-w44-resolved" && b.StateLabel == "Completed");
                    var liveBatch = Assert.Single(vm.CleaningOperationBatches, b =>
                        b.Id is not ("batch-w44-cancelled" or "batch-w44-review-held" or "batch-w44-resolved"));
                    Assert.Contains("conflict", liveBatch.ReplayLabel, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("paused by you", liveBatch.ReplayLabel, StringComparison.OrdinalIgnoreCase);
                    Assert.True(liveBatch.ProgressValue > 0 && liveBatch.ProgressValue < 1.0);
                    return true;
                });

                // Exercise Pause/Resume/Cancel command on latest batch replay.
                await fixture.OnActorTaskAsync(() => vm.ResumeLatestCleaningBatchReplayCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => !vm.IsCleaningReplayResumeAvailable && vm.IsCleaningReplayPauseAvailable);
                await fixture.OnActorTaskAsync(() => vm.PauseLatestCleaningBatchReplayCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => vm.IsCleaningReplayResumeAvailable);
                await fixture.OnActorTaskAsync(() => vm.CancelLatestCleaningBatchReplayCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => !vm.IsCleaningReplayCancellationAvailable);
            }

            // Full restart against the same persisted root directory -> all batches and recovery next steps reload intact.
            await using (var restarted = await Wave44CleanActorFixture.CreateAsync(root, keepRoot: false))
            {
                await restarted.InitializeAndOpenCleaningAsync();
                var vm2 = restarted.ViewModel;
                await restarted.OnActorTaskAsync(() => vm2.RefreshCleaningAssistantCommand.ExecuteAsync(null));
                await restarted.WaitUntilOnActorAsync(() => vm2.CleaningOperationBatches.Count == 4);

                await restarted.OnActorAsync(() =>
                {
                    Assert.True(vm2.HasCleaningOperationBatches);
                    Assert.Contains(vm2.CleaningOperationBatches, b => b.Id == "batch-w44-cancelled" && b.StateLabel == "Cancelled");
                    Assert.Contains(vm2.CleaningOperationBatches, b => b.Id == "batch-w44-review-held" && b.StateLabel == "Needs review");
                    Assert.Contains(vm2.CleaningOperationBatches, b => b.Id == "batch-w44-resolved" && b.StateLabel == "Completed");
                    var restartedLive = Assert.Single(vm2.CleaningOperationBatches, b =>
                        b.Id is not ("batch-w44-cancelled" or "batch-w44-review-held" or "batch-w44-resolved"));
                    Assert.Contains("2/3", restartedLive.ReplayLabel, StringComparison.Ordinal);
                    Assert.Contains("1 conflict", restartedLive.ReplayLabel, StringComparison.OrdinalIgnoreCase);
                    Assert.False(string.IsNullOrWhiteSpace(restartedLive.RecoveryLabel));
                    return true;
                });
            }
        }
        finally
        {
            Wave44CleanActorFixture.TryDelete(root);
        }
    }

    // Requirement L3295:
    // CMP-002 transactional mode transitions (Focus/Grouped/Classic, Sender/Category/MailingList, Reset),
    // Show All Mail -> Return source/filter restoration, IsMailListInteractionEnabled holding, and command mask edge.
    [Fact]
    public async Task Cmp002_transactional_inbox_modes_all_mail_return_and_command_mask_behave_honestly_L3295()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-modes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var fixture = await Wave44CleanActorFixture.CreateAsync(root, keepRoot: false);
            await fixture.SeedAccountAsync("acct-w44-modes", MailProviderKind.ImapSmtp, includeAllMail: true);
            await fixture.SeedMessagesAsync("acct-w44-modes", "bob@example.test", "Budget Review", "Let us review", count: 2);
            await fixture.InitializeAndOpenMailAsync(2);

            var vm = fixture.ViewModel;
            await fixture.OnActorTaskAsync(() => vm.SetInboxModeCommand.ExecuteAsync("Focus"));
            await fixture.WaitUntilOnActorAsync(() => vm.IsFocusInboxMode && vm.IsMailListInteractionEnabled);

            await fixture.OnActorTaskAsync(() => vm.SetInboxModeCommand.ExecuteAsync("Grouped"));
            await fixture.WaitUntilOnActorAsync(() => vm.IsGroupedInboxMode && vm.IsGroupedBySenderDimension);

            await fixture.OnActorTaskAsync(() => vm.SetGroupedMailboxDimensionCommand.ExecuteAsync("MailingList"));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(vm.IsGroupedByObservedListIdDimension);
                Assert.Contains("List-ID", vm.GroupedDimensionExplanation, StringComparison.Ordinal);
                return true;
            });

            await fixture.OnActorTaskAsync(() => vm.SetGroupedMailboxDimensionCommand.ExecuteAsync("Category"));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(vm.IsGroupedByCategoryDimension);
                return true;
            });

            // Select All Mail -> filters clear; Return -> restores saved search and inbox folder while keeping interaction enabled afterwards.
            await fixture.OnActorAsync(() =>
            {
                vm.SearchText = "Budget";
                return true;
            });
            await fixture.OnActorTaskAsync(() => vm.RefreshCommand.ExecuteAsync(null));
            await fixture.WaitUntilOnActorAsync(() => vm.MailLoading.IsReady);

            await fixture.OnActorTaskAsync(() => vm.ShowAllMailCommand.ExecuteAsync(null));
            await fixture.WaitUntilOnActorAsync(() => vm.IsAllMailScopeSelected && vm.CanRestorePreviousMailView && vm.IsMailListInteractionEnabled);
            Assert.Equal(string.Empty, await fixture.OnActorAsync(() => vm.SearchText));

            await fixture.OnActorTaskAsync(() => vm.RestorePreviousMailViewCommand.ExecuteAsync(null));
            await fixture.WaitUntilOnActorAsync(() => !vm.IsAllMailScopeSelected && !vm.CanRestorePreviousMailView && vm.IsMailListInteractionEnabled);
            Assert.Equal("Budget", await fixture.OnActorAsync(() => vm.SearchText));

            // Healthy mode state leaves ResetInboxModesCommand as a safe no-op without dropping the interaction mask;
            // explicit Classic transition cleanly exits Grouped mode.
            await fixture.OnActorTaskAsync(() => vm.ResetInboxModesCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(vm.IsMailListInteractionEnabled);
                return true;
            });
            await fixture.OnActorTaskAsync(() => vm.SetInboxModeCommand.ExecuteAsync("Classic"));
            await fixture.WaitUntilOnActorAsync(() => vm.IsClassicInboxMode && vm.IsMailListInteractionEnabled);
        }
        finally
        {
            Wave44CleanActorFixture.TryDelete(root);
        }
    }

    // Requirement L1753 (UI VM integration):
    // ToggleFeaturedContactFavoriteCommand carries 0114 GraphContactClaimInstance and refuses
    // mutating a recreated same-ID contact row when displayed VM card is stale.
    [Fact]
    public async Task Graph_0114_featured_contact_favorite_command_refuses_stale_deleted_recreated_claim_L1753()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-vm114-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var fixture = await Wave44CleanActorFixture.CreateAsync(root, keepRoot: false);
            await fixture.SeedAccountAsync("acct-vm-114", MailProviderKind.MicrosoftGraph);
            var account = Assert.Single(await fixture.Store.ListAccountsAsync(CancellationToken.None));
            var incarnation = account.AccountIncarnationId!;

            var contactId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("vm-graph-114"))).ToLowerInvariant();
            await fixture.Store.UpsertContactsAsync(
                [new Contact(contactId, "Ada Graph VM", ["ada-vm@graph.example"], IsFavorite: false, SourceAccountId: "acct-vm-114")],
                CancellationToken.None);

            var dbKey = await fixture.Services.GetRequiredService<ISecretStore>()
                .ReadAsync("tapal.local-store.key", CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(dbKey));
            var claim1 = Guid.NewGuid().ToString("N");
            InsertGraphClaim(fixture.DatabasePath, dbKey!, "acct-vm-114", incarnation, contactId, "prov-vm-1", claim1);

            await fixture.InitializeAndOpenMailAsync(0);
            var vm = fixture.ViewModel;
            await fixture.OnActorAsync(() =>
            {
                vm.OpenContactsCompanionCommand.Execute(null);
                return true;
            });
            await fixture.OnActorTaskAsync(() => vm.WaitForCompanionLoadAsync());
            await fixture.OnActorTaskAsync(() => vm.SearchContactsCommand.ExecuteAsync(null));
            await fixture.WaitUntilOnActorAsync(() => vm.HasContactsFeaturedContact && vm.Contacts.Any(c => c.Id == contactId));

            // Generic DeleteContactsAsync refuses Graph-claimed rows; retire claim out-of-band, recreate Contact ID with claim2,
            // and verify stale UI card must be refused without mutating successor.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Store.DeleteContactsAsync([contactId], CancellationToken.None));
            RetireGraphClaim(fixture.DatabasePath, dbKey!, contactId);
            await fixture.Store.DeleteContactsAsync([contactId], CancellationToken.None);
            await fixture.Store.UpsertContactsAsync(
                [new Contact(contactId, "Ada Graph VM", ["ada-vm@graph.example"], IsFavorite: false, SourceAccountId: "acct-vm-114")],
                CancellationToken.None);
            var claim2 = Guid.NewGuid().ToString("N");
            InsertGraphClaim(fixture.DatabasePath, dbKey!, "acct-vm-114", incarnation, contactId, "prov-vm-1", claim2);

            await fixture.OnActorTaskAsync(() => vm.ToggleFeaturedContactFavoriteCommand.ExecuteAsync(null));

            await fixture.OnActorAsync(() =>
            {
                Assert.Contains("refresh Contacts", vm.StatusText, StringComparison.OrdinalIgnoreCase);
                return true;
            });
            var current = Assert.Single((await fixture.Store.ListContactsAsync(new ContactQuery("Ada Graph VM", 10), new PageRequest(0, 10), CancellationToken.None)).Items);
            Assert.False(current.IsFavorite);
        }
        finally
        {
            Wave44CleanActorFixture.TryDelete(root);
        }
    }

    private static void InsertGraphClaim(
        string dbPath,
        string dbKey,
        string accountId,
        string accountIncarnationId,
        string contactId,
        string providerContactId,
        string claimInstanceId)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using (var keyCmd = conn.CreateCommand())
        {
            keyCmd.CommandText = $"PRAGMA key = '{dbKey.Replace("'", "''")}';";
            keyCmd.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO graph_contact_link_claims (
                account_id, account_incarnation_id, tenant_id, user_object_id,
                folder_kind, folder_id, provider_contact_id, contact_id,
                reported_parent_folder_id, claim_instance_id)
            VALUES ($acct, $inc, $tenant, $uid, 'default', '', $pcid, $cid, NULL, $claim);
            """;
        cmd.Parameters.AddWithValue("$acct", accountId);
        cmd.Parameters.AddWithValue("$inc", accountIncarnationId);
        cmd.Parameters.AddWithValue("$tenant", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("$uid", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("$pcid", providerContactId);
        cmd.Parameters.AddWithValue("$cid", contactId);
        cmd.Parameters.AddWithValue("$claim", claimInstanceId);
        cmd.ExecuteNonQuery();
    }

    private static void RetireGraphClaim(string dbPath, string dbKey, string contactId)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using (var keyCmd = conn.CreateCommand())
        {
            keyCmd.CommandText = $"PRAGMA key = '{dbKey.Replace("'", "''")}';";
            keyCmd.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM graph_contact_link_claims WHERE contact_id = $cid COLLATE BINARY;";
        cmd.Parameters.AddWithValue("$cid", contactId);
        cmd.ExecuteNonQuery();
    }

    private sealed class Wave44CleanActorFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly bool keepRoot;
        private readonly ServiceProvider services;
        private bool disposed;

        private Wave44CleanActorFixture(
            string root,
            bool keepRoot,
            string databasePath,
            ServiceProvider services,
            ILocalMailStore store,
            MainWindowViewModel viewModel)
        {
            this.root = root;
            this.keepRoot = keepRoot;
            DatabasePath = databasePath;
            this.services = services;
            Store = store;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services => services;
        internal string DatabasePath { get; }
        internal ILocalMailStore Store { get; }
        internal MainWindowViewModel ViewModel { get; }

        internal static async Task<Wave44CleanActorFixture> CreateAsync(string root, bool keepRoot)
        {
            Directory.CreateDirectory(root);
            TestLiveUiDispatcher.EnsureInitialized();
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            var platform = services.GetRequiredService<IPlatformServices>();
            var dbPath = Path.Combine(platform.Paths.DataDirectory, "tapal.db");
            var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            return new Wave44CleanActorFixture(root, keepRoot, dbPath, services, store, vm);
        }

        internal async Task SeedAccountAsync(string accountId, MailProviderKind kind, bool includeAllMail = false)
        {
            var email = $"{accountId}@example.com";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var identities = services.GetRequiredService<LocalIdentityStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var identity = new MailIdentity($"{accountId}:primary", accountId, email, accountId, null);
            var draft = new StoredImapSmtpAccount(
                accountId,
                accountId,
                email,
                "custom-imap-smtp",
                "imap.example.test",
                993,
                MailTransportSecurity.SslTls,
                "smtp.example.test",
                465,
                MailTransportSecurity.SslTls,
                MailAuthenticationKind.BasicPassword,
                email,
                $"secret-{accountId}",
                100,
                true)
            {
                Identities = [identity],
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await config.SaveAsync(issued, CancellationToken.None, owner);
            await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
            await Store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, kind, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);

            var folders = new List<MailFolder>
            {
                new($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                new($"{accountId}-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new($"{accountId}-trash", issued.AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
            };
            if (includeAllMail)
            {
                folders.Add(new MailFolder($"{accountId}-allmail", issued.AccountId, "All Mail", WellKnownFolder.AllMail, "[Gmail]/All Mail", 0, 0));
            }
            await Store.UpsertFoldersAsync(folders, CancellationToken.None);
        }

        internal async Task SeedMessagesAsync(string accountId, string from, string subject, string body, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var id = $"msg-{accountId}-{i}";
                await Store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary(
                            id,
                            accountId,
                            $"{accountId}-inbox",
                            from,
                            [$"{accountId}@example.com"],
                            [],
                            $"{subject} {i}",
                            body,
                            DateTimeOffset.UtcNow.AddMinutes(-i - 1),
                            IsRead: false,
                            IsFlagged: false,
                            HasAttachments: false,
                            ThreadId: $"thread-{id}",
                            ProviderMessageId: $"pid-{id}"),
                        body,
                        $"<p>{body}</p>",
                        [],
                        [],
                        false),
                    null,
                    CancellationToken.None);
            }
        }

        internal async Task InitializeAndOpenCleaningAsync()
        {
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            await OnActorTaskAsync(() => ViewModel.InitializeAsync());
            if (await OnActorAsync(() => ViewModel.IsFirstRunOnboardingActive))
                await OnActorTaskAsync(() => ViewModel.SkipOnboardingCommand.ExecuteAsync(null));
            await OnActorAsync(() =>
            {
                ViewModel.OpenCleaningWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilOnActorAsync(() => !ViewModel.IsFirstRunOnboardingActive);
        }

        internal async Task InitializeAndOpenMailAsync(int minMessages)
        {
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            await OnActorTaskAsync(() => ViewModel.InitializeAsync());
            if (await OnActorAsync(() => ViewModel.IsFirstRunOnboardingActive))
                await OnActorTaskAsync(() => ViewModel.SkipOnboardingCommand.ExecuteAsync(null));
            await OnActorAsync(() =>
            {
                ViewModel.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilOnActorAsync(() => ViewModel.MailLoading.IsReady && ViewModel.Messages.Count >= minMessages);
        }

        internal Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);

        internal Task OnActorTaskAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        internal async Task WaitUntilOnActorAsync(Func<bool> condition)
        {
            for (var i = 0; i < 400; i++)
            {
                if (await OnActorAsync(condition)) return;
                await Task.Delay(25);
            }
            Assert.True(await OnActorAsync(condition), "Timed out waiting for Wave44 cleaning/modes condition.");
        }

        public async ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                disposed = true;
                await OnActorTaskAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (!keepRoot)
            {
                TryDelete(root);
            }
        }

        internal static void TryDelete(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
