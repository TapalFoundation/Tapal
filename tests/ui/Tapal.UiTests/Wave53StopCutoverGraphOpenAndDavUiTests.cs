// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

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
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave53StopCutoverGraphOpenAndDavUiTests
{
    static Wave53StopCutoverGraphOpenAndDavUiTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task ViewModel_stop_routes_through_durable_journal_and_projects_tombstone_and_rollback_safely_L1164_L1166()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w53-stop-{Guid.NewGuid():N}");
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
            const string accountId = "acct-w53-stop-vm";
            await using (var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var identity = new MailIdentity($"{accountId}:primary", accountId, $"{accountId}@example.com", "Stop VM", null);
                var draft = new StoredImapSmtpAccount(
                    accountId, "Stop VM", $"{accountId}@example.com", "custom-imap-smtp",
                    "imap.example.test", 993, MailTransportSecurity.SslTls,
                    "smtp.example.test", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.BasicPassword, $"{accountId}@example.com", "secret-stop-w53", 100, true)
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
            const string folderId = "acct-w53-stop-inbox";
            await store.UpsertFoldersAsync(
                [new MailFolder(folderId, accountId, "Inbox", Tapal.Core.Domain.WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);

            var msg = new MailMessage(
                new MailMessageSummary(
                    "msg-w53-stop-1", accountId, folderId, "sender@example.com", [$"{accountId}@example.com"], [],
                    "Stop Journal Ticket", "Body", DateTimeOffset.UtcNow, false, false, false, "thread-s1", "801"),
                "Body", "<p>Body</p>", [], [], false);
            var loc = new RemoteMessageLocation("INBOX", "801", 1);
            await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(msg, loc, null, CancellationToken.None);
            var fetch = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                new ProviderContentFetchRequest(accountId, msg.Summary.Id, folderId, ProviderContentFetchRoute.Imap, "801", loc),
                CancellationToken.None);
            var ticket = Assert.IsType<ProviderContentFetchTicket>(fetch.Ticket);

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
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == accountId);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.SelectedAccount?.Id == accountId && vm.CanReviewProviderContentRecovery);

            await TestLiveUiDispatcher.InvokeAsync(() => vm.ReviewProviderContentRecoveryCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () => vm.IsProviderContentRecoveryConfirmationOpen && vm.CanStopReviewedProviderContentAttempts);

            await TestLiveUiDispatcher.InvokeAsync(() => vm.StopReviewedProviderContentAttemptsCommand.ExecuteAsync(null));
            await WaitUntilAsync(vm, () => !vm.IsProviderContentRecoveryBusy && vm.LastStopUsedDurableJournal);

            var stopOpId = await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.True(vm.LastStopUsedDurableJournal);
                Assert.NotNull(vm.LastStopJournalOperationId);
                Assert.NotEqual(Guid.Empty, vm.LastStopJournalOperationId!.Value);
                Assert.Null(vm.LastStopPrepareHoldCode);
                Assert.Equal(1, vm.LastStopAcknowledgedCount);
                Assert.Null(vm.LastStopUnconfirmedToken);
                Assert.False(vm.LastStopInterrupted);
                return vm.LastStopJournalOperationId.Value;
            });

            var projected = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.InspectDurableStopReceiptAsync(stopOpId, accountId, incarnationId));
            Assert.Equal(HistoricalStopOperationState.Complete, projected.State);
            Assert.Equal(1, projected.AcknowledgedCount);
            Assert.False(projected.ExposesRawTokens);
            Assert.False(projected.GrantsRetryCapability);
            Assert.DoesNotContain(ticket.Token, projected.Summary, StringComparison.Ordinal);

            // RemovedAccountTombstone + HeldBackupRollback projections stay fail-closed and token-free.
            var custody = await TestLiveUiDispatcher.InvokeAsync(() => vm.LifetimeAndStopRosterCustody);
            var removalOpId = Guid.NewGuid();
            var tombstoneObs = new ProviderContentStopDurableReceiptObservation(
                ProviderContentStopDurableReadKind.RemovedAccountTombstone,
                RemovalTombstone: new ProviderContentStopRemovalTombstoneReceipt(
                    stopOpId, accountId, incarnationId, removalOpId, 2, DateTimeOffset.UtcNow, "LiveComplete"));
            var removedProj = custody.ProjectDurableStopReceipt(
                tombstoneObs, stopOpId, accountId, incarnationId, 1, 1, isDisposed: false);
            Assert.Equal(HistoricalStopOperationState.RemovedAccountTombstone, removedProj.State);
            Assert.Equal(2, removedProj.TotalTickets);
            Assert.False(removedProj.HasReviewRequiredTickets);
            Assert.False(removedProj.ExposesRawTokens);
            Assert.False(removedProj.GrantsRetryCapability);

            var mismatchedProj = custody.ProjectDurableStopReceipt(
                tombstoneObs, stopOpId, "other-account", incarnationId, 1, 1, isDisposed: false);
            Assert.Equal(HistoricalStopOperationState.Held, mismatchedProj.State);
            Assert.Equal("removal_tombstone_scope_mismatch", mismatchedProj.RefusalReason);

            var rollbackObs = new ProviderContentStopDurableReceiptObservation(
                ProviderContentStopDurableReadKind.HeldBackupRollback,
                RollbackVerdict: new ProviderContentStopRollbackFenceVerdict(
                    ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected,
                    new ProviderContentStopHistoryHeadSnapshot(1, 1, 0, 0, new string('a', 64), DateTimeOffset.UtcNow),
                    new ProviderContentStopHistoryHeadSnapshot(2, 2, 0, 0, new string('b', 64), DateTimeOffset.UtcNow),
                    "backup_rollback_generation_regression"));
            var rollbackProj = custody.ProjectDurableStopReceipt(
                rollbackObs, stopOpId, accountId, incarnationId, 1, 1, isDisposed: false);
            Assert.Equal(HistoricalStopOperationState.HeldBackupRollback, rollbackProj.State);
            Assert.True(rollbackProj.HasReviewRequiredTickets);
            Assert.Equal("backup_rollback_generation_regression", rollbackProj.RefusalReason);

            // Null/mixed incarnation rosters remain barred from durable journal cutover (preserving legacy fallback gate).
            var nullIncarnationVerdict = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.VerifyStopRosterCommonIncarnation(accountId, [("t1", accountId, null)]));
            Assert.False(nullIncarnationVerdict.CanOfferJournalStop);
            var mixedIncarnationVerdict = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.VerifyStopRosterCommonIncarnation(accountId, [("t1", accountId, incarnationId), ("t2", accountId, Guid.NewGuid().ToString("N"))]));
            Assert.False(mixedIncarnationVerdict.CanOfferJournalStop);
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Graph_CP007_open_in_provider_verifies_DI_http200_weblink_itemid_tenant_mime_and_confirmation_L2736_L2730()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w53-graph-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        TestLiveUiDispatcher.EnsureInitialized();
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            Assert.NotNull(services.GetRequiredService<IGraphSelectedMessageWebRouteClient>());
            Assert.NotNull(services.GetRequiredService<ITapalDavCapabilityPolicy>());

            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            var identities = services.GetRequiredService<LocalIdentityStore>();
            const string accountId = "acct-w53-graph";
            const string tenantId = "11111111-2222-3333-4444-555555555555";
            const string objectId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var identity = new MailIdentity($"{accountId}:primary", accountId, "alex@contoso.example", "Alex Contoso", null);
                var draft = new StoredImapSmtpAccount(
                    accountId, "Contoso Graph", "alex@contoso.example", GraphProvider.Descriptor.Id,
                    "graph.microsoft.com", 443, MailTransportSecurity.SslTls,
                    "graph.microsoft.com", 443, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.OAuth2Bearer, "alex@contoso.example", "secret-graph-w53", 100, true)
                {
                    Identities = [identity],
                    MicrosoftPrincipal = new MicrosoftOAuthPrincipal(
                        tenantId, objectId, $"https://login.microsoftonline.com/{tenantId}/v2.0"),
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var prov = await config.BeginGraphProvisioningAsync(draft, owner, CancellationToken.None);
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await identities.SaveAsync(new LocalIdentityProfile(accountId, [identity]), CancellationToken.None);
                await store.UpsertAccountAsync(
                    new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.MicrosoftGraph, true)
                    {
                        AccountIncarnationId = prov.Account.AccountIncarnationId
                    },
                    CancellationToken.None);
            }

            const string inboxId = "acct-w53-graph-inbox";
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, accountId, "Inbox", Tapal.Core.Domain.WellKnownFolder.Inbox, "inbox", 2, 1)],
                CancellationToken.None);

            const string smimeProviderId = "AAMkW53GraphMsg1==";
            var smimeMsg = new MailMessage(
                new MailMessageSummary(
                    "msg-smime-w53", accountId, inboxId, "partner@bank.example", ["alex@contoso.example"], [],
                    "Encrypted Business Statement", "[Encrypted content]", DateTimeOffset.UtcNow.AddMinutes(-2),
                    false, false, true, "thread-g1", smimeProviderId),
                "Encrypted S/MIME message.", string.Empty, [],
                [new AttachmentMetadata("att-w53-p7m", "smime.p7m", "application/pkcs7-mime", 128, new string('0', 64), "blob-w53")],
                false);
            var plainMsg = new MailMessage(
                new MailMessageSummary(
                    "msg-plain-w53", accountId, inboxId, "colleague@contoso.example", ["alex@contoso.example"], [],
                    "Weekly Sync", "Agenda notes", DateTimeOffset.UtcNow.AddMinutes(-1),
                    true, false, false, "thread-g2", "AAMkW53PlainMsg2=="),
                "Agenda notes", "<p>Agenda notes</p>", [], [], false);
            await store.UpsertMessageAsync(smimeMsg, null, CancellationToken.None);
            await store.UpsertMessageAsync(plainMsg, null, CancellationToken.None);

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
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == accountId);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.MailLoading.IsReady && vm.VisibleMessages.Any(r => r.Id == "msg-smime-w53"));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.VisibleSelectedMessage = Assert.Single(vm.VisibleMessages, r => r.Id == "msg-smime-w53");
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.SelectedMessage?.Id == "msg-smime-w53" &&
                vm.SelectedMessageDetail?.MessageId == "msg-smime-w53" &&
                vm.IsSelectedMessageUnsupportedEncrypted);

            var validWebLink =
                $"https://outlook.office365.com/owa/?ItemID={Uri.EscapeDataString(smimeProviderId)}&exvsurl=1&viewmodel=ReadMessageItem";
            var validClient = new FakeGraphWebRouteClient(new GraphSelectedMessageWebRoute(smimeProviderId, validWebLink));

            var unconfirmed = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: false, routeClientOverride: validClient));
            Assert.False(unconfirmed.IsAdmitted);
            Assert.Equal("explicit_confirmation_required", unconfirmed.RefusalReason);

            var consumer = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: true,
                    userExplicitlyConfirmed: true, routeClientOverride: validClient));
            Assert.False(consumer.IsAdmitted);
            Assert.Equal("personal_consumer_graph_web_route_held", consumer.RefusalReason);

            var missingPrincipal = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", string.Empty, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: true, routeClientOverride: validClient));
            Assert.False(missingPrincipal.IsAdmitted);
            Assert.Equal("missing_bound_graph_principal_or_message_id", missingPrincipal.RefusalReason);

            var untrustedTransport = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: true, usesTrustedNoRedirectNoCookieTransport: false, routeClientOverride: validClient));
            Assert.False(untrustedTransport.IsAdmitted);
            Assert.Equal("unverified_or_untrusted_graph_web_route", untrustedTransport.RefusalReason);

            var spoofedHostClient = new FakeGraphWebRouteClient(new GraphSelectedMessageWebRoute(
                smimeProviderId,
                $"https://outlook.live.com/owa/?ItemID={Uri.EscapeDataString(smimeProviderId)}&exvsurl=1&viewmodel=ReadMessageItem"));
            var spoofedHost = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: true, routeClientOverride: spoofedHostClient));
            Assert.False(spoofedHost.IsAdmitted);
            Assert.Equal("graph_weblink_itemid_or_host_not_admitted", spoofedHost.RefusalReason);

            var wrongItemClient = new FakeGraphWebRouteClient(new GraphSelectedMessageWebRoute(
                smimeProviderId,
                "https://outlook.office365.com/owa/?ItemID=DIFFERENT&exvsurl=1&viewmodel=ReadMessageItem"));
            var wrongItem = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: true, routeClientOverride: wrongItemClient));
            Assert.False(wrongItem.IsAdmitted);
            Assert.Equal("graph_weblink_itemid_or_host_not_admitted", wrongItem.RefusalReason);

            var admitted = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: true, routeClientOverride: validClient));
            Assert.True(admitted.IsAdmitted);
            Assert.True(admitted.DisclosesUnsupportedLocalState);
            Assert.Equal("outlook.office365.com", admitted.DestinationHost);
            Assert.Equal(validWebLink, admitted.DestinationUri);

            // Plain unencrypted message fails closed even with valid webLink.
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.VisibleSelectedMessage = Assert.Single(vm.VisibleMessages, r => r.Id == "msg-plain-w53");
                return true;
            });
            await WaitUntilAsync(vm, () =>
                vm.SelectedMessage?.Id == "msg-plain-w53" &&
                vm.SelectedMessageDetail?.MessageId == "msg-plain-w53" &&
                !vm.IsSelectedMessageUnsupportedEncrypted);

            var plainRefused = await TestLiveUiDispatcher.InvokeAsync(() =>
                vm.ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
                    "tok", tenantId, objectId, isPersonalConsumerAccount: false,
                    userExplicitlyConfirmed: true, routeClientOverride: new FakeGraphWebRouteClient(
                        new GraphSelectedMessageWebRoute("AAMkW53PlainMsg2==",
                            "https://outlook.office365.com/owa/?ItemID=AAMkW53PlainMsg2%3D%3D&exvsurl=1&viewmodel=ReadMessageItem"))));
            Assert.False(plainRefused.IsAdmitted);
            Assert.Equal("mime_security_observation_not_unsupported_encrypted", plainRefused.RefusalReason);

            // Direct confirmation drift guard on TapalMessageTrustBandService.
            var trust = new TapalMessageTrustBandService();
            var initialReq = new GraphOpenInProviderBindingRequest(
                accountId, "inc-1", "alex@contoso.example", tenantId, objectId, false,
                "msg-smime-w53", "tok-1", smimeProviderId, true, "S/MIME EnvelopedData",
                new GraphObservedWebRouteEvidence(smimeProviderId, validWebLink, true, true),
                true, 5);
            Assert.Equal(
                "graph_selection_or_principal_changed",
                trust.EvaluateObservedGraphOpenInProviderFallback(initialReq, initialReq with { TenantId = "other-tenant" }).RefusalReason);
            Assert.Equal(
                "graph_selection_or_principal_changed",
                trust.EvaluateObservedGraphOpenInProviderFallback(initialReq, initialReq with { PrincipalObjectId = "other-oid" }).RefusalReason);
            Assert.Equal(
                "graph_selection_or_principal_changed",
                trust.EvaluateObservedGraphOpenInProviderFallback(initialReq, initialReq with { ViewGeneration = 6 }).RefusalReason);
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DavCapabilityPolicy_explicitly_reports_unavailable_and_enforces_account_principal_incarnation_L1667()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w53-dav-{Guid.NewGuid():N}");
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
            const string accountId = "acct-w53-dav";
            await using (var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    accountId, "DAV Check", "dav@example.test", "custom-imap-smtp",
                    "imap.example.test", 993, MailTransportSecurity.SslTls,
                    "smtp.example.test", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.BasicPassword, "dav@example.test", "secret-dav", 100, true);
                using var prov = await config.BeginImapProvisioningAsync(draft, lease, CancellationToken.None);
                await config.SaveAsync(prov.Account, CancellationToken.None, lease);
                await store.UpsertAccountAsync(
                    new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = prov.Account.AccountIncarnationId
                    },
                    CancellationToken.None);
            }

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
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == accountId);
                return true;
            });
            await WaitUntilAsync(vm, () => vm.SelectedAccount?.Id == accountId);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Equal(TapalDavCapabilityState.Unavailable, vm.DavCapabilityStatus.State);
                Assert.False(vm.DavCapabilityStatus.IsCalDavEnabled);
                Assert.False(vm.DavCapabilityStatus.IsCardDavEnabled);
                Assert.Equal("dav_capability_unavailable", vm.DavCapabilityStatus.DiagnosticCode);

                var missingPrincipal = vm.EvaluateDavCapabilityAction("sync-calendar", principalId: null);
                Assert.False(missingPrincipal.IsAdmitted);
                Assert.Equal(TapalDavCapabilityState.RequiresExplicitPrincipalAndIncarnation, missingPrincipal.CapabilityStatus.State);
                Assert.Equal("dav_missing_account_principal_or_incarnation", missingPrincipal.RefusalReason);

                var unavailableWithPrincipal = vm.EvaluateDavCapabilityAction("sync-calendar", principalId: "principal-w53");
                Assert.False(unavailableWithPrincipal.IsAdmitted);
                Assert.Equal(TapalDavCapabilityState.Unavailable, unavailableWithPrincipal.CapabilityStatus.State);
                Assert.Equal("dav_capability_unavailable", unavailableWithPrincipal.RefusalReason);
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

    [Fact]
    public void CredentialSelectionTransition_reconciles_all_six_routes_without_relaxation_L1826()
    {
        var custody = new TapalLifetimeAndStopRosterCustodyService();
        var inc1 = Guid.NewGuid().ToString("N");
        var inc2 = Guid.NewGuid().ToString("N");
        var activeObs = new CredentialRegistryV1Observation(
            CredentialRegistryV1ObservationStatus.AuthenticatedActive,
            Guid.NewGuid().ToString("N"),
            2,
            new string('a', 64),
            MutatedStorage: false,
            RedactedDiagnosticCode: null);
        var absentObs = new CredentialRegistryV1Observation(
            CredentialRegistryV1ObservationStatus.AbsentExactKey,
            null, null, null, false, "registry_exact_key_absent");

        CredentialSelectionTransitionEvidence Base(CredentialSelectionTransitionKind kind) =>
            new(
                kind, "acct-1", inc1, inc1,
                "gmail", "gmail", "oauth2Bearer", "oauth2Bearer", "sub-1", "sub-1",
                activeObs, HasTypedOldAndProposedConfigurations: true, HasPriorAnchoredTransitionEvidence: true);

        // 1. Codec relaxation forbidden globally.
        var relaxed = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.ReconnectSameIdentity) with { RelaxesCodecMatrix = true });
        Assert.False(relaxed.IsAllowedWithoutExplicitReset);
        Assert.Equal("codec_matrix_relaxation_forbidden", relaxed.HoldCode);

        // 2. InitialSelection: missing-state fresh-incarnation inference refused.
        var inferredInitial = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.InitialSelection) with
            {
                ExistingIncarnationId = null,
                RegistryObservation = absentObs,
                InferredFreshIncarnationFromMissingState = true
            });
        Assert.False(inferredInitial.IsAllowedWithoutExplicitReset);
        Assert.Equal("cannot_infer_fresh_incarnation_from_missing_state", inferredInitial.HoldCode);

        var validInitial = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.InitialSelection) with { ExistingIncarnationId = null });
        Assert.True(validInitial.IsAllowedWithoutExplicitReset);

        // 3. ReconnectSameIdentity: succeeds only with exact equality + anchored transition evidence.
        var validReconnect = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.ReconnectSameIdentity));
        Assert.True(validReconnect.IsAllowedWithoutExplicitReset);

        var unanchoredReconnect = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.ReconnectSameIdentity) with { HasPriorAnchoredTransitionEvidence = false });
        Assert.False(unanchoredReconnect.IsAllowedWithoutExplicitReset);
        Assert.Equal("missing_prior_anchored_transition_evidence", unanchoredReconnect.HoldCode);

        // 4. ProfileOrAuthChange & 5. UsernameOrPrincipalChange always require reviewed transition.
        var profileChange = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.ProfileOrAuthChange) with { CandidateProfileId = "custom-imap-smtp" });
        Assert.False(profileChange.IsAllowedWithoutExplicitReset);
        Assert.True(profileChange.RequiresReviewedReselection);
        Assert.Equal("profile_or_auth_change_reviewed_transition_required", profileChange.HoldCode);

        var principalChange = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.UsernameOrPrincipalChange) with { CandidatePrincipalKey = "sub-2" });
        Assert.False(principalChange.IsAllowedWithoutExplicitReset);
        Assert.True(principalChange.RequiresReviewedReselection);
        Assert.Equal("username_or_principal_change_reviewed_transition_required", principalChange.HoldCode);

        // 6. AccountRecreation requires distinct incarnation + prior removal witness.
        var sameIncarnationRec = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.AccountRecreation));
        Assert.False(sameIncarnationRec.IsAllowedWithoutExplicitReset);
        Assert.Equal("account_recreation_requires_distinct_incarnation", sameIncarnationRec.HoldCode);

        var distinctIncarnationRec = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.AccountRecreation) with { CandidateIncarnationId = inc2 });
        Assert.False(distinctIncarnationRec.IsAllowedWithoutExplicitReset);
        Assert.Equal("account_recreation_reviewed_reselection_required", distinctIncarnationRec.HoldCode);

        // 7. MergeRoute explicitly held with distinct disposition for missing vs present anchor.
        var mergeUnanchored = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.MergeRoute) with { HasPriorAnchoredTransitionEvidence = false });
        Assert.False(mergeUnanchored.IsAllowedWithoutExplicitReset);
        Assert.Equal("merge_route_unsupported_without_prior_anchor", mergeUnanchored.HoldCode);

        var mergeAnchored = custody.ReconcileCredentialSelectionTransition(
            Base(CredentialSelectionTransitionKind.MergeRoute));
        Assert.False(mergeAnchored.IsAllowedWithoutExplicitReset);
        Assert.Equal("merge_route_requires_reviewed_reselection", mergeAnchored.HoldCode);
    }

    private sealed class FakeGraphWebRouteClient(GraphSelectedMessageWebRoute? route) : IGraphSelectedMessageWebRouteClient
    {
        public Task<GraphSelectedMessageWebRoute?> ObserveSelectedMessageWebRouteAsync(
            string accessToken,
            string providerMessageId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(route);
    }

    private static async Task WaitUntilAsync(MainWindowViewModel vm, Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(condition)) return;
            await Task.Delay(25);
        }
        Assert.True(await TestLiveUiDispatcher.InvokeAsync(condition), "Timed out waiting for Wave53 UI condition.");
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
