// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Avalonia.Platform.Storage;
using Innvt.Framework.Abstractions.Services;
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

public sealed class Wave45StopReceiptsAndImportTests
{
    static Wave45StopReceiptsAndImportTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirements L1156 (D3c historical Stop receipts through UI actor with clock-reversal rescan)
    // and L1158 (D3d note: compact retired-operation tombstone vs never-issued without token leak).
    [Fact]
    public async Task Historical_stop_receipts_and_retired_tombstones_project_safely_through_ui_actor_L1156()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-stop-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            const string accountId = "acct-w45-stop";
            await using (var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var identity = new MailIdentity($"{accountId}:primary", accountId, $"{accountId}@example.com", "Stop Account", null);
                var draft = new StoredImapSmtpAccount(
                    accountId, "Stop Account", $"{accountId}@example.com", "custom-imap-smtp",
                    "imap.example.test", 993, MailTransportSecurity.SslTls,
                    "smtp.example.test", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.BasicPassword, $"{accountId}@example.com", "secret-stop", 100, true)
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

            var account = Assert.Single(await store.ListAccountsAsync(CancellationToken.None));
            var incarnationId = account.AccountIncarnationId!;
            const string folderId = "acct-w45-stop-inbox";
            await store.UpsertFoldersAsync(
                [new MailFolder(folderId, accountId, "Inbox", Tapal.Core.Domain.WellKnownFolder.Inbox, "INBOX", 4, 0)],
                CancellationToken.None);

            // Issue 4 fetch tickets for 4 messages so 0089 foreign key / trigger proofs pass naturally.
            var fetchTokens = new List<ProviderContentFetchTicket>(4);
            for (var i = 1; i <= 4; i++)
            {
                var msgId = $"msg-w45-stop-{i}";
                var msg = new MailMessage(
                    new MailMessageSummary(
                        msgId, accountId, folderId, "sender@example.com", [$"{accountId}@example.com"], [],
                        $"Stop Message {i}", "Body", DateTimeOffset.UtcNow.AddMinutes(-i),
                        false, false, false, $"t-{i}", $"30{i}"),
                    "Body", "<p>Body</p>", [], [], false);
                await store.UpsertMessageAsync(msg, null, CancellationToken.None);
                var loc = new RemoteMessageLocation("INBOX", $"30{i}", 1);
                await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(
                    msg, loc, null, CancellationToken.None);
                var admission = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                    new ProviderContentFetchRequest(accountId, msgId, folderId, ProviderContentFetchRoute.Imap, $"30{i}", loc),
                    CancellationToken.None);
                Assert.Equal(ProviderContentFetchAdmissionKind.Ready, admission.Kind);
                fetchTokens.Add(admission.Ticket!);
            }

            var platform = services.GetRequiredService<IPlatformServices>();
            var dbPath = Path.Combine(platform.Paths.DataDirectory, "tapal.db");
            var dbKey = await services.GetRequiredService<ISecretStore>()
                .ReadAsync("tapal.local-store.key", CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(dbKey));

            var activeOpId = Guid.Parse("11111111222233334444555566667777");
            var retiredOpId = Guid.Parse("aaaaaaaabbbbccccddddeeeeffffffff");
            var neverIssuedOpId = Guid.Parse("99999999888877776666555544443333");

            // Seed one active 0089 Ready operation with all 3 ticket states (Acknowledged, Unconfirmed, NotAttempted)
            // + one terminal operation then atomically retire the second via 0091 ordinary retirement trigger.
            SeedStopOperationsAndRetireOne(dbPath, dbKey!, accountId, incarnationId, activeOpId, retiredOpId, fetchTokens);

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
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });

            // Skewed future cursor triggers D3b full rescan inside RefreshHistoricalStopReceiptsAsync and
            // projects Acknowledged, Unconfirmed, NotAttempted, HeldReviewRequired, RetiredTombstone, and NeverIssued.
            var futureCursor = new ProviderContentStopDiscoveryCursor(
                AccountId: accountId,
                AccountIncarnationId: incarnationId,
                CreatedAtUtc: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
                OperationId: activeOpId);

            var projections = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.RefreshHistoricalStopReceiptsAsync(
                    accountId,
                    incarnationId,
                    explicitOperationIds: [retiredOpId, neverIssuedOpId],
                    cursorProbe: futureCursor,
                    cancellationToken: CancellationToken.None));

            var activeProj = Assert.Single(projections, p => p.OperationId == activeOpId);
            Assert.Equal(HistoricalStopOperationState.Complete, activeProj.State);
            Assert.Equal(1, activeProj.AcknowledgedCount);
            Assert.Equal(1, activeProj.UnconfirmedCount);
            Assert.Equal(1, activeProj.NotAttemptedCount);
            Assert.Equal(1, activeProj.HeldReviewRequiredCount);
            Assert.False(activeProj.ExposesRawTokens);
            Assert.False(activeProj.GrantsRetryCapability);
            foreach (var token in fetchTokens)
            {
                Assert.DoesNotContain(token.Token, activeProj.Summary, StringComparison.Ordinal);
                Assert.DoesNotContain(token.Token, vm.HistoricalStopReceiptSummary, StringComparison.Ordinal);
            }

            var retiredProj = Assert.Single(projections, p => p.OperationId == retiredOpId);
            Assert.Equal(HistoricalStopOperationState.RetiredTombstone, retiredProj.State);
            Assert.NotNull(retiredProj.RetiredAtUtc);
            Assert.False(retiredProj.ExposesRawTokens);
            Assert.False(retiredProj.GrantsRetryCapability);

            var neverProj = Assert.Single(projections, p => p.OperationId == neverIssuedOpId);
            Assert.Equal(HistoricalStopOperationState.NeverIssued, neverProj.State);
            Assert.False(neverProj.GrantsRetryCapability);

            // Selection change guard holds projection safely without overwriting active state.
            var staleRead = new ProviderContentStopReceiptReadResult(
                ProviderContentStopReceiptReadKind.Retired,
                RetiredOperation: new ProviderContentStopRetiredOperationReceipt(retiredOpId, accountId, incarnationId, 1, DateTimeOffset.UtcNow));
            var heldOnSelectionChange = vm.LifetimeAndStopRosterCustody.ProjectHistoricalStopReceipt(
                staleRead, retiredOpId, accountId, incarnationId, capturedSelectionVersion: 1, currentSelectionVersion: 2, isDisposed: false);
            Assert.Equal(HistoricalStopOperationState.Held, heldOnSelectionChange.State);
            Assert.Equal("selection_changed_or_disposed", heldOnSelectionChange.RefusalReason);

            // Sovereign open-source mode & offline-capable check (L3184 note).
            var sovereignSvc = new TapalSovereignFoundationService();
            var offlineDecision = sovereignSvc.ClassifyDomainOperation(
                SovereignHostingMode.LocalOnly,
                OperationOnlineRequirement.LocalCapable,
                isServerReachable: false);
            Assert.True(offlineDecision.IsAllowed);
            var topology = sovereignSvc.GetHostingTopology(SovereignHostingMode.LocalOnly);
            Assert.True(topology.PreservesLocalCoreDuringProviderOutage);
            Assert.False(topology.SupportsFederation);
        }
        finally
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
            TryDelete(root);
        }
    }

    // Requirement L2156 (Wave 44 Honest Hold #6): Stream-based EML import via ApplyAcceptedImportFileSelection
    // flows end-to-end through ReloadAccountsAsync -> LoadFoldersAndMessagesAsync -> LoadMessagesAsync
    // and presents the imported message without Seatbelt path denials.
    [Fact]
    public async Task Eml_stream_import_flows_through_reload_pipeline_into_messages_L2156()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-eml-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            const string accountId = "acct-w45-import";
            await using (var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var identity = new MailIdentity($"{accountId}:primary", accountId, $"{accountId}@example.com", "Import Owner", null);
                var draft = new StoredImapSmtpAccount(
                    accountId, "Import Owner", $"{accountId}@example.com", "custom-imap-smtp",
                    "imap.example.test", 993, MailTransportSecurity.SslTls,
                    "smtp.example.test", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.BasicPassword, $"{accountId}@example.com", "secret-import", 100, true)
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
            await store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", Tapal.Core.Domain.WellKnownFolder.Inbox, "INBOX", 0, 0)],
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
                vm.OpenMailWorkspaceCommand.Execute(null);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.Accounts.Any(a => a.Id == accountId));

            const string emlContent =
                "From: exporter@partner.example\r\n" +
                "To: acct-w45-import@example.com\r\n" +
                "Subject: Wave45 Stream EML Import Subject\r\n" +
                "Message-ID: <w45-import-001@partner.example>\r\n" +
                "Date: Wed, 23 Dec 2026 10:00:00 +0000\r\n" +
                "\r\nHello from stream EML import.\r\n";
            var emlBytes = Encoding.UTF8.GetBytes(emlContent);
            var proxyFile = Wave43ImportExportFilesAndBacklogTests.InMemoryStorageFileProxy.Create(
                "wave45-import.eml",
                emlBytes);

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
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Contains("wave45-import.eml", vm.EmlImportSourceCaption, StringComparison.Ordinal);
                Assert.Contains("Imported 1 .eml message", vm.MailImportStatus, StringComparison.Ordinal);
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "local-imported-mail");
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.SelectedAccount?.Id == "local-imported-mail" &&
                vm.MailLoading.IsReady &&
                vm.Folders.Any(f => f.Id == "local-imported-mail-inbox"));
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var importedFolder = Assert.Single(vm.Folders, f => f.Id == "local-imported-mail-inbox");
                Assert.Equal(1, importedFolder.Total);
                vm.SelectedFolder = importedFolder;
                return true;
            });
            await TestLiveUiDispatcher.InvokeAsync(() => vm.RefreshCommand.ExecuteAsync(null));

            // Reload pipeline updated Accounts + Folders to include local-imported-mail (1 message),
            // persisted the exact imported EML row in SQLite with IsEnabled=false local-archive status,
            // and verified SelectedFolder -> RefreshCommand Ready + SelectedMessageDetail (L2163).
            var localImportedAccount = Assert.Single(
                await store.ListAccountsAsync(CancellationToken.None),
                a => string.Equals(a.Id, "local-imported-mail", StringComparison.Ordinal));
            Assert.False(localImportedAccount.IsEnabled);
            Assert.Null(localImportedAccount.AccountIncarnationId);

            var persistedPage = await store.ListMessagesAsync(
                "local-imported-mail",
                "local-imported-mail-inbox",
                new PageRequest(0, 10),
                CancellationToken.None);
            var imported = Assert.Single(persistedPage.Items);
            Assert.Equal("Wave45 Stream EML Import Subject", imported.Subject);
            Assert.Equal("local-imported-mail", imported.AccountId);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.True(vm.MailLoading.IsReady);
                var uiMsg = Assert.Single(
                    vm.Messages,
                    m => string.Equals(m.Subject, "Wave45 Stream EML Import Subject", StringComparison.Ordinal));
                Assert.Equal("local-imported-mail", uiMsg.AccountId);
                Assert.Equal("Wave45 Stream EML Import Subject", vm.SelectedMessage?.Subject);
                Assert.NotNull(vm.SelectedMessageDetail);
                return true;
            });
        }
        finally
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
            TryDelete(root);
        }
    }

    private static void SeedStopOperationsAndRetireOne(
        string dbPath,
        string dbKey,
        string accountId,
        string incarnationId,
        Guid activeOpId,
        Guid retiredOpId,
        IReadOnlyList<ProviderContentFetchTicket> tickets)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using (var keyCmd = conn.CreateCommand())
        {
            keyCmd.CommandText = $"PRAGMA key = '{dbKey.Replace("'", "''")}';";
            keyCmd.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        var created = "2026-12-23T01:00:00.0000000+00:00";
        var ready = "2026-12-23T01:00:05.0000000+00:00";
        var acked = "2026-12-23T01:00:10.0000000+00:00";
        var retired = "2026-12-23T02:00:00.0000000+00:00";

        // 1. Insert Active Stop operation (3 tickets: Acknowledged, Unconfirmed, NotAttempted).
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO provider_content_stop_operations(operation_id,account_id,account_incarnation_id,total_tickets,state,created_at_utc,ready_at_utc)
                VALUES($op,$acct,$inc,3,'Preparing',$created,NULL);
                """;
            cmd.Parameters.AddWithValue("$op", activeOpId.ToString("N"));
            cmd.Parameters.AddWithValue("$acct", accountId);
            cmd.Parameters.AddWithValue("$inc", incarnationId);
            cmd.Parameters.AddWithValue("$created", created);
            cmd.ExecuteNonQuery();
        }

        for (var ord = 0; ord < 3; ord++)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO provider_content_stop_tickets(operation_id,ordinal,fetch_token,fetch_created_at_utc,state)
                VALUES($op,$ord,$tok,$fc,'NotAttempted');
                """;
            cmd.Parameters.AddWithValue("$op", activeOpId.ToString("N"));
            cmd.Parameters.AddWithValue("$ord", ord);
            cmd.Parameters.AddWithValue("$tok", tickets[ord].Token);
            cmd.Parameters.AddWithValue("$fc", tickets[ord].CreatedAtUtc.ToUniversalTime().ToString("O"));
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE provider_content_stop_operations SET state='Ready',ready_at_utc=$r WHERE operation_id=$op;";
            cmd.Parameters.AddWithValue("$r", ready);
            cmd.Parameters.AddWithValue("$op", activeOpId.ToString("N"));
            cmd.ExecuteNonQuery();
        }

        // Advance ordinal 0 -> Unconfirmed -> Acknowledged; ordinal 1 -> Unconfirmed; keep ordinal 2 -> NotAttempted.
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE provider_content_stop_tickets SET state='Unconfirmed' WHERE operation_id=$op AND ordinal IN (0,1);
                UPDATE provider_content_stop_tickets
                SET state='Acknowledged',result_kind='AlreadyCommitted',fetch_kind='Current',publication_kind='Committed',
                    publication_hold_code=NULL,ticket_cancellation_changed=0,acknowledged_at_utc=$ack
                WHERE operation_id=$op AND ordinal=0;
                """;
            cmd.Parameters.AddWithValue("$op", activeOpId.ToString("N"));
            cmd.Parameters.AddWithValue("$ack", acked);
            cmd.ExecuteNonQuery();
        }

        // 2. Insert second terminal operation and atomically retire it via 0091 ordinary retirement trigger.
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO provider_content_stop_operations(operation_id,account_id,account_incarnation_id,total_tickets,state,created_at_utc,ready_at_utc)
                VALUES($op,$acct,$inc,1,'Preparing',$created,NULL);
                INSERT INTO provider_content_stop_tickets(operation_id,ordinal,fetch_token,fetch_created_at_utc,state)
                VALUES($op,0,$tok,$fc,'NotAttempted');
                UPDATE provider_content_stop_operations SET state='Ready',ready_at_utc=$r WHERE operation_id=$op;
                UPDATE provider_content_stop_tickets SET state='Unconfirmed' WHERE operation_id=$op AND ordinal=0;
                UPDATE provider_content_stop_tickets
                SET state='Acknowledged',result_kind='AlreadyCommitted',fetch_kind='Current',publication_kind='Committed',
                    publication_hold_code=NULL,ticket_cancellation_changed=0,acknowledged_at_utc=$ack
                WHERE operation_id=$op AND ordinal=0;
                INSERT INTO provider_content_stop_ordinary_retirement_admissions(
                    operation_id,account_id,account_incarnation_id,expected_ticket_count,expected_created_at_utc,expected_ready_at_utc,retired_at_utc)
                VALUES($op,$acct,$inc,1,$created,$r,$ret);
                """;
            cmd.Parameters.AddWithValue("$op", retiredOpId.ToString("N"));
            cmd.Parameters.AddWithValue("$acct", accountId);
            cmd.Parameters.AddWithValue("$inc", incarnationId);
            cmd.Parameters.AddWithValue("$created", created);
            cmd.Parameters.AddWithValue("$r", ready);
            cmd.Parameters.AddWithValue("$ack", acked);
            cmd.Parameters.AddWithValue("$ret", retired);
            cmd.Parameters.AddWithValue("$tok", tickets[3].Token);
            cmd.Parameters.AddWithValue("$fc", tickets[3].CreatedAtUtc.ToUniversalTime().ToString("O"));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static async Task WaitUntilAsync(MainWindowViewModel vm, Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(condition)) return;
            await Task.Delay(25);
        }
        var diag = await TestLiveUiDispatcher.InvokeAsync(() =>
            $"Timed out waiting for Wave45 Stop/Import condition. " +
            $"Account={vm.SelectedAccount?.Id ?? "<null>"}, Folder={vm.SelectedFolder?.Id ?? "<null>"}, " +
            $"Folders=[{string.Join(",", vm.Folders.Select(f => f.Id))}], " +
            $"Messages={vm.Messages.Count}, Loading={vm.MailLoading.State}:{vm.MailLoading.Detail}, " +
            $"Status={vm.StatusText}");
        Assert.True(await TestLiveUiDispatcher.InvokeAsync(condition), diag);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}
