using System.Text;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Mapping;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.IntegrationTests;

public sealed class ImapSmtpProviderTests
{
    [Fact]
    public void Mime_mapper_preserves_provider_operation_identity()
    {
        const string identity = "00112233445566778899aabbccddeeff";
        var request = SendRequest("hello@example.com", "Stable identity") with
        {
            ClientOperationId = identity
        };

        var message = MimeKitMessageMapper.ToMimeMessage(request);
        var roundTrip = MimeKitMessageMapper.FromMimeMessage(message);

        Assert.Equal(ProviderOperationIdentity.ToMessageId(identity), message.MessageId);
        Assert.Equal(identity, message.Headers[ProviderOperationIdentity.HeaderName]);
        Assert.Equal(identity, roundTrip.ClientOperationId);
    }

    [Fact]
    public void Provider_profiles_and_folder_normalization_cover_phase_three_targets()
    {
        var profileIds = WellKnownProviderProfiles.All.Select(profile => profile.Id).ToArray();

        Assert.Equal(
            [
                "icloud",
                "yahoo",
                "fastmail",
                "zoho",
                "gmx-com",
                "mailbox-org",
                "gmail-imap",
                "outlook-imap",
                "godaddy-professional",
                "godaddy-microsoft-365"
            ],
            profileIds);
        var zoho = WellKnownProviderProfiles.All.Single(profile => profile.Id == "zoho");
        Assert.Equal(new MailServerEndpoint("imap.zoho.com", 993, MailTransportSecurity.SslTls), zoho.Imap);
        Assert.Equal(new MailServerEndpoint("smtp.zoho.com", 465, MailTransportSecurity.SslTls), zoho.Smtp);
        Assert.Equal(MailAuthenticationKind.AppPassword, zoho.SupportedAuthentication[0]);

        var gmx = WellKnownProviderProfiles.All.Single(profile => profile.Id == "gmx-com");
        Assert.Equal(new MailServerEndpoint("imap.gmx.com", 993, MailTransportSecurity.SslTls), gmx.Imap);
        Assert.Equal(new MailServerEndpoint("mail.gmx.com", 587, MailTransportSecurity.StartTls), gmx.Smtp);
        Assert.Equal([MailAuthenticationKind.BasicPassword, MailAuthenticationKind.AppPassword], gmx.SupportedAuthentication);

        var mailboxOrg = WellKnownProviderProfiles.All.Single(profile => profile.Id == "mailbox-org");
        Assert.Equal(new MailServerEndpoint("imap.mailbox.org", 993, MailTransportSecurity.SslTls), mailboxOrg.Imap);
        Assert.Equal(new MailServerEndpoint("smtp.mailbox.org", 465, MailTransportSecurity.SslTls), mailboxOrg.Smtp);
        Assert.Equal([MailAuthenticationKind.AppPassword, MailAuthenticationKind.BasicPassword], mailboxOrg.SupportedAuthentication);

        Assert.DoesNotContain(profileIds, id => id is "aol" or "exchange" or "proton-bridge");
        Assert.Equal(WellKnownFolder.Inbox, FolderNormalizer.Normalize("Inbox", "INBOX"));
        Assert.Equal(WellKnownFolder.Sent, FolderNormalizer.Normalize("Sent Mail", "[Gmail]/Sent Mail"));
        Assert.Equal(WellKnownFolder.Drafts, FolderNormalizer.Normalize("Drafts", "Drafts"));
        Assert.Equal(WellKnownFolder.Trash, FolderNormalizer.Normalize("Deleted Items", "Deleted Items"));
        Assert.Equal(WellKnownFolder.Junk, FolderNormalizer.Normalize("Spam", "[Gmail]/Spam"));
        Assert.Equal(WellKnownFolder.Archive, FolderNormalizer.Normalize("Archive", "Archive"));
        Assert.Equal(WellKnownFolder.AllMail, FolderNormalizer.Normalize("All Mail", "[Gmail]/All Mail"));
        Assert.Equal(WellKnownFolder.Custom, FolderNormalizer.Normalize("Receipts", "Projects/Receipts"));
    }

    [Fact]
    public async Task Imap_sync_discovers_folders_saves_summaries_bodies_attachments_and_checkpoint()
    {
        using var fixture = ProviderStoreFixture.Create();
        var folder = new RemoteMailFolder("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 1, 1, true);
        var summary = RemoteSummary("42", "Standup notes", "alice@example.com");
        var message = RemoteMessage(folder, summary, "Full standup body", attachments:
        [
            new RemoteAttachment("notes.txt", "text/plain", Encoding.UTF8.GetBytes("agenda"))
        ]);
        var imap = new FakeImapGateway([folder], new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>
        {
            [folder.ProviderPath] = [summary]
        }, new Dictionary<string, RemoteMessage>
        {
            [summary.ProviderMessageId] = message
        });
        var service = fixture.CreateService(imap, new FakeSmtpGateway(), new FakePop3Gateway());

        var result = await service.SyncAsync(
            fixture.Settings,
            new ImapSmtpSyncOptions(DownloadBodies: true, BodyDownloadLimitPerFolder: 5, UseIdleWhenAvailable: true),
            CancellationToken.None);
        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: "standup",
                AccountIds: [fixture.Settings.AccountId],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);
        var read = await fixture.Store.ReadMessageAsync(search.Items.Single().Id, CancellationToken.None);

        Assert.Equal(1, result.FoldersDiscovered);
        Assert.Equal(1, result.MessagesImported);
        Assert.Equal(1, result.BodiesDownloaded);
        Assert.Single(search.Items);
        Assert.NotNull(read);
        Assert.Equal("Full standup body", read.PlainTextBody);
        Assert.Single(read.Attachments);
    }

    [Fact]
    public async Task Imap_search_sync_uses_provider_search_query_and_imports_matches()
    {
        using var fixture = ProviderStoreFixture.Create();
        var folder = new RemoteMailFolder("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 2, 1, true);
        var filler = new RemoteMessageSummary(
            ProviderMessageId: "41",
            ThreadId: "thread-41",
            From: "bulk@example.com",
            To: ["reader@example.com"],
            Cc: [],
            Subject: "Quarterly planning filler",
            BodyPreview: "quarterly planning update",
            Date: DateTimeOffset.Parse("2026-06-15T10:00:00Z"),
            IsRead: true,
            IsFlagged: false,
            HasAttachments: false);
        var target = new RemoteMessageSummary(
            ProviderMessageId: "42",
            ThreadId: "thread-42",
            From: "ceo@example.com",
            To: ["board@example.com"],
            Cc: ["assistant@example.com"],
            Subject: "Quarterly planning board packet",
            BodyPreview: "quarterly planning target",
            Date: DateTimeOffset.Parse("2026-06-20T10:00:00Z"),
            IsRead: false,
            IsFlagged: true,
            HasAttachments: true);
        var imap = new FakeImapGateway([folder], new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>
        {
            [folder.ProviderPath] = [filler, target]
        }, new Dictionary<string, RemoteMessage>());
        var service = fixture.CreateService(imap, new FakeSmtpGateway(), new FakePop3Gateway());
        var query = new MailSearchQuery(
            Query: "quarterly",
            AccountIds: [fixture.Settings.AccountId],
            FolderId: null,
            LabelId: null,
            After: new DateOnly(2026, 6, 1),
            Before: new DateOnly(2026, 6, 30),
            UnreadOnly: true,
            FlaggedOnly: true)
        {
            From = "ceo",
            To = "board",
            HasAttachments = true
        };

        var translated = ImapSearchQueryBuilder.FromMailSearchQuery(query);
        var result = await service.SyncSearchAsync(
            fixture.Settings,
            new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: true),
            query,
            CancellationToken.None);
        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: "quarterly",
                AccountIds: [fixture.Settings.AccountId],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.NotNull(translated);
        Assert.Equal("quarterly", translated.Text);
        Assert.Equal("ceo", translated.From);
        Assert.Equal("board", translated.To);
        Assert.True(translated.HasAttachments);
        Assert.Equal(1, result.MessagesImported);
        Assert.Equal(0, imap.FetchSummaryCalls);
        var searchRequest = Assert.Single(imap.SearchRequests);
        Assert.Equal(folder.ProviderPath, searchRequest.Folder.ProviderPath);
        Assert.Equal("ceo", searchRequest.Query.From);
        var imported = Assert.Single(search.Items);
        Assert.Equal("42", imported.ProviderMessageId);
        Assert.Equal("Quarterly planning board packet", imported.Subject);
    }

    [Fact]
    public async Task Pop3_sync_refuses_unbound_route_and_enforces_explicit_enrollment_for_bound_sync()
    {
        using var fixture = ProviderStoreFixture.Create(settings => settings with
        {
            PreferPop3Import = true,
            Pop3 = new MailServerEndpoint("pop.example.com", 995, MailTransportSecurity.SslTls)
        });
        var unboundService = fixture.CreateService(
            new FakeImapGateway(
                [],
                new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
                new Dictionary<string, RemoteMessage>()),
            new FakeSmtpGateway(),
            new FakePop3Gateway());

        var syncFailure = await Assert.ThrowsAsync<ProviderSyncFailedException>(() =>
            unboundService.SyncAsync(
                fixture.Settings,
                new ImapSmtpSyncOptions(DownloadBodies: true, BodyDownloadLimitPerFolder: 10, UseIdleWhenAvailable: false),
                CancellationToken.None));
        Assert.IsType<NotSupportedException>(syncFailure.InnerException);

        var searchFailure = await Assert.ThrowsAsync<ProviderSyncFailedException>(() =>
            unboundService.SyncSearchAsync(
                fixture.Settings,
                new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 10, UseIdleWhenAvailable: false),
                new MailSearchQuery(
                    Query: "legacy",
                    AccountIds: [fixture.Settings.AccountId],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false),
                CancellationToken.None));
        Assert.IsType<NotSupportedException>(searchFailure.InnerException);

        var descriptor = new Tapal.Data.Store.Pop3MaildropDescriptor(
            fixture.Settings.Pop3!.Host,
            fixture.Settings.Pop3.Port,
            Tapal.Data.Store.Pop3ScopeTransportSecurity.SslTls,
            fixture.Settings.Credential.Kind,
            fixture.Settings.Credential.UserName);
        const string scopeToken = "0123456789abcdef0123456789abcdef";

        var popFailure = await Assert.ThrowsAsync<ProviderSyncFailedException>(() =>
            unboundService.SyncPop3Async(
                new Tapal.Providers.ImapSmtp.Sync.Pop3ContentSyncRequest(
                    fixture.Settings,
                    scopeToken,
                    ExpectedAccountLifecycleVersion: 1,
                    descriptor,
                    InitialFolderId: "INBOX",
                    DownloadBodies: false),
                CancellationToken.None));
        Assert.IsType<NotSupportedException>(popFailure.InnerException);

        var rawService = fixture.CreateService(
            new FakeImapGateway(
                [],
                new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
                new Dictionary<string, RemoteMessage>()),
            new FakeSmtpGateway(),
            new Tapal.Providers.ImapSmtp.Protocol.MailKitPop3Gateway());

        var unenrolledFailure = await Assert.ThrowsAsync<ProviderSyncFailedException>(() =>
            rawService.SyncPop3Async(
                new Tapal.Providers.ImapSmtp.Sync.Pop3ContentSyncRequest(
                    fixture.Settings,
                    scopeToken,
                    ExpectedAccountLifecycleVersion: 1,
                    descriptor,
                    InitialFolderId: "INBOX",
                    DownloadBodies: false),
                CancellationToken.None));
        Assert.IsType<InvalidOperationException>(unenrolledFailure.InnerException);

        await fixture.Store.UpsertAccountAsync(
            new MailAccount(
                fixture.Settings.AccountId,
                fixture.Settings.DisplayName,
                fixture.Settings.EmailAddress,
                MailProviderKind.Pop3,
                IsEnabled: true),
            CancellationToken.None);
        var state = await fixture.Store.ReadPop3ScopeStateAsync(fixture.Settings.AccountId, CancellationToken.None);
        Assert.NotNull(state.AccountLifecycleVersion);
        var enrolled = await fixture.Store.EnrollPop3ScopeAsync(
            new Tapal.Data.Store.Pop3ScopeEnrollmentRequest(
                fixture.Settings.AccountId,
                state.AccountLifecycleVersion!.Value,
                ExpectedPredecessorScopeToken: null,
                scopeToken,
                descriptor),
            CancellationToken.None);
        Assert.Equal(Tapal.Data.Store.Pop3ScopeEnrollmentKind.Enrolled, enrolled.Kind);

        var summary = await rawService.SyncPop3Async(
            new Tapal.Providers.ImapSmtp.Sync.Pop3ContentSyncRequest(
                fixture.Settings,
                scopeToken,
                state.AccountLifecycleVersion.Value,
                descriptor,
                InitialFolderId: "INBOX",
                DownloadBodies: false),
            CancellationToken.None);
        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: string.Empty,
                AccountIds: [fixture.Settings.AccountId],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal(0, summary.FoldersDiscovered);
        Assert.Equal(0, summary.MessagesImported);
        Assert.Empty(search.Items);
    }

    [Fact]
    public async Task Queued_provider_operations_replay_and_leave_failures_pending_for_retry()
    {
        using var fixture = ProviderStoreFixture.Create();
        await fixture.SeedLocalMessagesAsync(
            ("INBOX", WellKnownFolder.Inbox, "local-42", "42"),
            ("Archive", WellKnownFolder.Archive, "local-43", "43"),
            ("Archive", WellKnownFolder.Archive, "local-44", "44"));
        var imap = new FakeImapGateway(
            [],
            new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
            new Dictionary<string, RemoteMessage>());
        var smtp = new FakeSmtpGateway();
        var service = fixture.CreateService(imap, smtp, new FakePop3Gateway());
        var location42 = new RemoteMessageLocation("INBOX", "42", 1);
        var location43 = new RemoteMessageLocation("Archive", "43", 1);
        var location44 = new RemoteMessageLocation("Archive", "44", 1);
        var request = SendRequest("hello@example.com", "Phase 3 send");

        await service.QueueSendAsync(fixture.Settings, request, CancellationToken.None);
        await service.QueueDraftAsync(fixture.Settings, request, "Drafts", CancellationToken.None);
        await service.QueueMoveAsync(fixture.Settings, location42, "Archive", "local-42", CancellationToken.None);
        await service.QueueFlagAsync(fixture.Settings, location42, true, "local-42", CancellationToken.None);
        await service.QueueMarkReadAsync(fixture.Settings, location42, true, "local-42", CancellationToken.None);
        await service.QueueArchiveAsync(fixture.Settings, location43, "Archive", "local-43", CancellationToken.None);
        // Soft deletion is covered by the Trash move/restore regressions; this case exercises permanent deletion.
        await service.QueueDeleteAsync(fixture.Settings, location42, permanent: true, "local-42", CancellationToken.None);
        await service.QueueRestoreAsync(fixture.Settings, location44, "INBOX", "local-44", CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);
        var pendingAfterSuccess = await fixture.Store.GetPendingOperationsAsync(20, CancellationToken.None);

        Assert.Equal(8, replay.Processed);
        Assert.Equal(8, replay.Succeeded);
        Assert.Empty(pendingAfterSuccess);
        Assert.Single(smtp.Sent);
        Assert.Single(imap.Drafts);
        // Archive is already the confirmed destination after Move, so the repeated Archive is a no-op.
        Assert.Equal(2, imap.Moves.Count);
        Assert.Single(imap.Deletes);
        Assert.Equal(2, imap.FlagSets.Count);

        var failing = fixture.CreateService(
            imap,
            new FakeSmtpGateway { FailSends = true },
            new FakePop3Gateway());
        await failing.QueueSendAsync(fixture.Settings, request, CancellationToken.None);

        var failedReplay = await failing.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);
        var replayableAfterFailure = await fixture.Store.GetPendingOperationsAsync(20, CancellationToken.None);
        var queuedAfterFailure = await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None);

        Assert.Equal(1, failedReplay.Failed);
        Assert.Empty(replayableAfterFailure);
        var scheduled = Assert.Single(queuedAfterFailure);
        Assert.Equal(1, scheduled.AttemptCount);
        Assert.NotNull(scheduled.AvailableAt);
        Assert.True(scheduled.AvailableAt > DateTimeOffset.UtcNow);
        Assert.Contains("IMAP/SMTP operation failed", scheduled.LastError, StringComparison.Ordinal);
        Assert.DoesNotContain("SMTP failed", scheduled.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Imap_remote_deletion_conflicts_fresh_action_but_satisfies_idempotent_delete()
    {
        using var fixture = ProviderStoreFixture.Create();
        await fixture.SeedLocalMessagesAsync(("INBOX", WellKnownFolder.Inbox, "local-42", "42"));
        var imap = new FakeImapGateway(
            [],
            new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
            new Dictionary<string, RemoteMessage>());
        imap.MissingMessageIds.Add("42");
        var service = fixture.CreateService(imap, new FakeSmtpGateway(), new FakePop3Gateway());
        var location = new RemoteMessageLocation("INBOX", "42");
        await service.QueueFlagAsync(
            fixture.Settings,
            location,
            isFlagged: true,
            localMessageId: "local-42",
            CancellationToken.None);
        await service.QueueDeleteAsync(
            fixture.Settings,
            location,
            permanent: true,
            localMessageId: "local-42",
            CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 10, CancellationToken.None);
        var conflict = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var secondReplay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 10, CancellationToken.None);

        Assert.Equal(2, replay.Processed);
        Assert.Equal(1, replay.Succeeded);
        Assert.Equal(1, replay.Conflicted);
        Assert.Equal(0, replay.Failed);
        Assert.Equal(MessageOperationKind.Flag, conflict.Kind);
        Assert.True(conflict.HasConflict);
        Assert.False(conflict.RequiresReview);
        Assert.Equal(0, secondReplay.Processed);
        Assert.Empty(imap.FlagSets);
        Assert.Empty(imap.Deletes);
    }

    [Fact]
    public async Task Imap_removed_destination_conflicts_move_without_retrying_provider_mutation()
    {
        using var fixture = ProviderStoreFixture.Create();
        await fixture.SeedLocalMessagesAsync(("INBOX", WellKnownFolder.Inbox, "local-42", "42"));
        var imap = new FakeImapGateway(
            [],
            new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
            new Dictionary<string, RemoteMessage>());
        imap.MissingDestinationPaths.Add("Removed Archive");
        var service = fixture.CreateService(imap, new FakeSmtpGateway(), new FakePop3Gateway());
        await service.QueueMoveAsync(
            fixture.Settings,
            new RemoteMessageLocation("INBOX", "42"),
            "Removed Archive",
            localMessageId: "local-42",
            CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 10, CancellationToken.None);
        var conflict = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.Equal(1, replay.Conflicted);
        Assert.Equal(0, replay.Failed);
        Assert.True(conflict.HasConflict);
        Assert.Contains("destination changed", conflict.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(imap.Moves);
    }

    [Fact]
    public async Task Cancelled_provider_replay_keeps_the_claim_for_safe_restart_recovery()
    {
        using var fixture = ProviderStoreFixture.Create();
        var service = fixture.CreateService(
            new FakeImapGateway([], new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(), new Dictionary<string, RemoteMessage>()),
            new FakeSmtpGateway { CancelSends = true },
            new FakePop3Gateway());
        await service.QueueSendAsync(
            fixture.Settings,
            SendRequest("hello@example.com", "Cancelled send"),
            CancellationToken.None);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None));

        Assert.Empty(await fixture.Store.GetPendingOperationsAsync(20, CancellationToken.None));
        var leased = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None));
        Assert.Equal(0, leased.AttemptCount);
        Assert.Null(leased.LastError);
        Assert.True(leased.ReplayLeaseExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Ambiguous_smtp_send_requires_review_and_does_not_auto_replay()
    {
        using var fixture = ProviderStoreFixture.Create();
        var smtp = new FakeSmtpGateway { LoseNextSendResponse = true };
        var imap = new FakeImapGateway(
            [],
            new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
            new Dictionary<string, RemoteMessage>());
        var service = fixture.CreateService(
            imap,
            smtp,
            new FakePop3Gateway());
        var queued = await service.QueueSendAsync(
            fixture.Settings,
            SendRequest("hello@example.com", "Check Sent first"),
            CancellationToken.None);

        var firstReplay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);
        var secondReplay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);
        var review = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None));

        Assert.Equal(1, firstReplay.Failed);
        Assert.Equal(0, secondReplay.Processed);
        Assert.True(review.RequiresReview);
        Assert.Contains("Check Sent", review.LastError, StringComparison.Ordinal);
        Assert.Equal(
            ProviderOperationIdentity.FromQueueOperation(queued.Id),
            Assert.Single(smtp.Sent).ClientOperationId);

        imap.ReportOperationIdentityPresent = true;
        var reconciliationReplay = await service.ReplayQueuedOperationsAsync(
            fixture.Settings,
            20,
            CancellationToken.None);
        Assert.Equal(0, reconciliationReplay.Processed);
        Assert.True(reconciliationReplay.HasHeldReview);
        Assert.False(await fixture.Store.MarkOperationReconciledAsync(queued.Id, DateTimeOffset.UtcNow, CancellationToken.None));
        var stillHeld = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None));
        Assert.True(stillHeld.RequiresReview);
        Assert.Equal(queued.Id, stillHeld.Id);
        Assert.Single(smtp.Sent);
    }

    [Fact]
    public async Task Imap_stripped_marker_fallback_requires_one_complete_exact_match()
    {
        using var fixture = ProviderStoreFixture.Create();
        var smtp = new FakeSmtpGateway { LoseNextSendResponse = true };
        var imap = new FakeImapGateway(
            [],
            new Dictionary<string, IReadOnlyList<RemoteMessageSummary>>(),
            new Dictionary<string, RemoteMessage>());
        var service = fixture.CreateService(imap, smtp, new FakePop3Gateway());
        await service.QueueSendAsync(
            fixture.Settings,
            SendRequest("hello@example.com", "Fallback fingerprint"),
            CancellationToken.None);

        Assert.Equal(1, (await service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None)).Failed);
        imap.FallbackExactMatchCount = 2;
        var ambiguousReplay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);
        Assert.Equal(0, ambiguousReplay.Processed);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None)).RequiresReview);

        imap.FallbackExactMatchCount = 1;
        var heldReplay = await service.ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);

        Assert.Equal(0, heldReplay.Processed);
        Assert.True(heldReplay.HasHeldReview);
        Assert.Null(imap.LastFallbackCriteria);
        Assert.Single(smtp.Sent);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None)).RequiresReview);
    }

    [Fact]
    public async Task Imap_recovered_read_and_delete_actions_complete_from_provider_state_without_repeating_mutation()
    {
        using var fixture = ProviderStoreFixture.Create();
        await fixture.SeedLocalMessagesAsync(
            ("INBOX", WellKnownFolder.Inbox, "local-17", "17"),
            ("INBOX", WellKnownFolder.Inbox, "local-18", "18"));
        var folder = new RemoteMailFolder("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 1, 0, true);
        var summary = RemoteSummary("17", "Already read", "sender@example.com") with { IsRead = true };
        var imap = new FakeImapGateway(
            [folder],
            new Dictionary<string, IReadOnlyList<RemoteMessageSummary>> { [folder.ProviderPath] = [summary] },
            new Dictionary<string, RemoteMessage>
            {
                [summary.ProviderMessageId] = RemoteMessage(folder, summary, "Already read", [])
            });
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "markread-recovered-imap",
                MessageOperationKind.MarkRead,
                fixture.Settings.AccountId,
                "local-17",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.MarkRead,
                    new MarkReadMailOperation(
                        new RemoteMessageLocation(folder.ProviderPath, summary.ProviderMessageId),
                        IsRead: true)),
                AttemptCount: 1),
            CancellationToken.None);
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "delete-recovered-imap",
                MessageOperationKind.Delete,
                fixture.Settings.AccountId,
                "local-18",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Delete,
                    new DeleteMailOperation(
                        new RemoteMessageLocation(folder.ProviderPath, "18"),
                        Permanent: true)),
                AttemptCount: 1),
            CancellationToken.None);

        var replay = await fixture.CreateService(imap, new FakeSmtpGateway(), new FakePop3Gateway())
            .ReplayQueuedOperationsAsync(fixture.Settings, 20, CancellationToken.None);

        Assert.Equal(2, replay.Succeeded);
        Assert.Empty(imap.FlagSets);
        Assert.Empty(imap.Deletes);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None));
    }

    private static RemoteMessageSummary RemoteSummary(string providerId, string subject, string from) =>
        new(
            ProviderMessageId: providerId,
            ThreadId: $"thread-{providerId}",
            From: from,
            To: ["reader@example.com"],
            Cc: [],
            Subject: subject,
            BodyPreview: subject,
            Date: DateTimeOffset.Parse("2026-05-22T10:00:00Z"),
            IsRead: false,
            IsFlagged: false,
            HasAttachments: false,
            UidValidity: 1u);

    private static RemoteMessage RemoteMessage(
        RemoteMailFolder folder,
        RemoteMessageSummary summary,
        string body,
        IReadOnlyList<RemoteAttachment> attachments) =>
        new(
            Summary: summary with { HasAttachments = attachments.Count > 0 },
            PlainTextBody: body,
            HtmlBody: $"<p>{body}</p>",
            RawMime: Encoding.UTF8.GetBytes($"Subject: {summary.Subject}\r\n\r\n{body}"),
            Parts: [],
            Attachments: attachments);

    private static SendMailRequest SendRequest(string to, string subject) =>
        new(
            From: "reader@example.com",
            To: [to],
            Cc: [],
            Bcc: [],
            Subject: subject,
            PlainTextBody: "Body",
            HtmlBody: null,
            Attachments: []);

    private sealed class ProviderStoreFixture : IDisposable
    {
        private ProviderStoreFixture(
            string root,
            LocalDevelopmentPlatformServices platform,
            SqliteLocalMailStore store,
            AccountConfigurationStore configStore,
            ImapSmtpAccountSettings settings)
        {
            Root = root;
            Platform = platform;
            Store = store;
            ConfigStore = configStore;
            Settings = settings;
        }

        public string Root { get; }

        public LocalDevelopmentPlatformServices Platform { get; }

        public SqliteLocalMailStore Store { get; }

        public AccountConfigurationStore ConfigStore { get; }

        public ImapSmtpAccountSettings Settings { get; }

        public static ProviderStoreFixture Create(
            Func<ImapSmtpAccountSettings, ImapSmtpAccountSettings>? configure = null)
        {
            var root = Directory.CreateTempSubdirectory("tapal-provider-tests-").FullName;
            var platform = new LocalDevelopmentPlatformServices(root);
            var settings = configure?.Invoke(DefaultSettings()) ?? DefaultSettings();
            platform.SecretStore.SaveAsync(settings.Credential.SecretName, "secret", CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            var configStore = new AccountConfigurationStore(platform, store);
            if (!settings.PreferPop3Import && settings.Pop3 is null)
            {
                (configStore, settings) = IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                        platform, store, settings, "secret", configStore, cancellationToken: CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }
            else
            {
                store.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            return new ProviderStoreFixture(root, platform, store, configStore, settings);
        }

        public ImapSmtpSyncService CreateService(
            IImapGateway imap,
            ISmtpGateway smtp,
            IPop3Gateway pop3) =>
            new(imap, smtp, pop3, Store, Platform.SecretStore, accountWriterAdmission: ConfigStore);

        public async Task SeedLocalMessagesAsync(
            params (string FolderPath, WellKnownFolder Kind, string LocalId, string ProviderId)[] items)
        {
            var folders = items
                .Select(item => (item.FolderPath, item.Kind))
                .Distinct()
                .Select(pair => new MailFolder(
                    $"folder-{pair.FolderPath}",
                    Settings.AccountId,
                    pair.FolderPath,
                    pair.Kind,
                    pair.FolderPath,
                    0,
                    0))
                .ToArray();
            await Store.UpsertFoldersAsync(folders, CancellationToken.None);

            var snapshots = items
                .Select(item => new ProviderMessageSnapshot(
                    new MailMessageSummary(
                        Id: item.LocalId,
                        AccountId: Settings.AccountId,
                        FolderId: $"folder-{item.FolderPath}",
                        From: "sender@example.com",
                        To: [Settings.EmailAddress],
                        Cc: [],
                        Subject: $"Subject {item.ProviderId}",
                        BodyPreview: $"Preview {item.ProviderId}",
                        Date: DateTimeOffset.Parse("2026-05-22T10:00:00Z"),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: null,
                        ProviderMessageId: item.ProviderId),
                    new RemoteMessageLocation(item.FolderPath, item.ProviderId, 1u)))
                .ToArray();
            var ingest = await Store.UpsertProviderMessageSummariesAsync(snapshots, CancellationToken.None);
            Assert.Equal(items.Length, ingest.Applied);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static ImapSmtpAccountSettings DefaultSettings() =>
            new(
                AccountId: "acct-provider",
                DisplayName: "Reader",
                EmailAddress: "reader@example.com",
                Imap: new MailServerEndpoint("imap.example.com", 993, MailTransportSecurity.SslTls),
                Smtp: new MailServerEndpoint("smtp.example.com", 587, MailTransportSecurity.StartTls),
                Pop3: null,
                Credential: new MailCredentialReference(
                    MailAuthenticationKind.AppPassword,
                    "reader@example.com",
                    "tapal.test.mail.secret"),
                PreferPop3Import: false,
                MaxMessagesPerFolder: 50);
    }

    private sealed class FakeImapGateway : IImapGateway, IImapRawMimeGateway, IImapOperationReconciliationGateway, IImapOperationStateGateway
    {
        private readonly IReadOnlyList<RemoteMailFolder> folders;
        private readonly IReadOnlyDictionary<string, IReadOnlyList<RemoteMessageSummary>> summariesByFolder;
        private readonly IReadOnlyDictionary<string, RemoteMessage> messagesByProviderId;

        public FakeImapGateway(
            IReadOnlyList<RemoteMailFolder> folders,
            IReadOnlyDictionary<string, IReadOnlyList<RemoteMessageSummary>> summariesByFolder,
            IReadOnlyDictionary<string, RemoteMessage> messagesByProviderId)
        {
            this.folders = folders;
            this.summariesByFolder = summariesByFolder;
            this.messagesByProviderId = messagesByProviderId;
        }

        public List<SaveDraftOperation> Drafts { get; } = [];

        public List<MoveMailOperation> Moves { get; } = [];

        public List<DeleteMailOperation> Deletes { get; } = [];

        public List<(RemoteMessageLocation Message, bool? IsRead, bool? IsFlagged)> FlagSets { get; } = [];

        public HashSet<string> MissingMessageIds { get; } = new(StringComparer.Ordinal);

        public HashSet<string> MissingDestinationPaths { get; } = new(StringComparer.Ordinal);

        public bool ReportOperationIdentityPresent { get; set; }

        public int FallbackExactMatchCount { get; set; }

        public bool FallbackSearchComplete { get; set; } = true;

        public ProviderOperationFallbackCriteria? LastFallbackCriteria { get; private set; }

        public List<(RemoteMailFolder Folder, RemoteMessageSearchQuery Query)> SearchRequests { get; } = [];

        public int FetchSummaryCalls { get; private set; }

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            CancellationToken cancellationToken) =>
            Task.FromResult(folders);

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            CancellationToken cancellationToken)
        {
            FetchSummaryCalls++;
            IReadOnlyList<RemoteMessageSummary> result =
                summariesByFolder.TryGetValue(folder.ProviderPath, out var summaries)
                    ? summaries.Take(limit).ToArray()
                    : [];
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            RemoteMessageSearchQuery query,
            CancellationToken cancellationToken)
        {
            SearchRequests.Add((folder, query));
            IReadOnlyList<RemoteMessageSummary> result =
                summariesByFolder.TryGetValue(folder.ProviderPath, out var summaries)
                    ? summaries.Where(summary => Matches(query, summary)).Take(limit).ToArray()
                    : [];
            return Task.FromResult(result);
        }

        public Task<RemoteMessage?> FetchMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            string providerMessageId,
            CancellationToken cancellationToken) =>
            Task.FromResult(messagesByProviderId.GetValueOrDefault(providerMessageId));

        public Task<ImapRawMimeContent> FetchRawMimeAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation expected,
            CancellationToken cancellationToken)
        {
            if (!messagesByProviderId.TryGetValue(expected.ProviderMessageId, out var remote))
            {
                throw new ProviderMessageNotFoundException("imap-smtp", "The mail server");
            }

            if (expected.UidValidity is { } epoch &&
                remote.Summary.UidValidity is { } remoteEpoch &&
                epoch != remoteEpoch)
            {
                throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
            }

            var from = string.IsNullOrWhiteSpace(remote.Summary.From) ? "sender@example.com" : remote.Summary.From;
            var to = remote.Summary.To.FirstOrDefault() ?? "reader@example.com";
            var attachments = remote.Attachments
                .Select(attachment => (attachment.FileName, attachment.ContentType, attachment.Content))
                .ToArray();
            var rawBytes = IntegrationAccountAdmissionHelper.BuildRawMimeBytes(
                from,
                to,
                remote.Summary.Subject,
                remote.PlainTextBody,
                attachments);
            return Task.FromResult(new ImapRawMimeContent(expected, rawBytes));
        }

        public Task<RemoteMessageState> GetMessageStateAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            CancellationToken cancellationToken) =>
            Task.FromResult(messagesByProviderId.TryGetValue(message.ProviderMessageId, out var remote)
                ? new RemoteMessageState(
                    true,
                    remote.Summary.IsRead,
                    remote.Summary.IsFlagged,
                    IsDeleted: false)
                : new RemoteMessageState(false, false, false, false));

        private static bool Matches(RemoteMessageSearchQuery query, RemoteMessageSummary summary)
        {
            if (!string.IsNullOrWhiteSpace(query.Text) &&
                !summary.Subject.Contains(query.Text, StringComparison.OrdinalIgnoreCase) &&
                !summary.BodyPreview.Contains(query.Text, StringComparison.OrdinalIgnoreCase) &&
                !summary.From.Contains(query.Text, StringComparison.OrdinalIgnoreCase) &&
                !summary.To.Concat(summary.Cc).Any(address => address.Contains(query.Text, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(query.From) &&
                !summary.From.Contains(query.From, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(query.To) &&
                !summary.To.Concat(summary.Cc).Any(address => address.Contains(query.To, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (query.After is not null && DateOnly.FromDateTime(summary.Date.UtcDateTime) < query.After.Value)
            {
                return false;
            }

            if (query.Before is not null && DateOnly.FromDateTime(summary.Date.UtcDateTime) > query.Before.Value)
            {
                return false;
            }

            return (!query.UnreadOnly || !summary.IsRead) &&
                   (!query.FlaggedOnly || summary.IsFlagged) &&
                   (!query.HasAttachments || summary.HasAttachments);
        }

        public Task SaveDraftAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest draft,
            string draftsFolderProviderPath,
            CancellationToken cancellationToken)
        {
            Drafts.Add(new SaveDraftOperation(draft, draftsFolderProviderPath));
            return Task.CompletedTask;
        }

        public Task<RemoteMessageMoveResult> MoveMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            string destinationFolderProviderPath,
            CancellationToken cancellationToken)
        {
            if (MissingDestinationPaths.Contains(destinationFolderProviderPath))
            {
                throw new ProviderDestinationNotFoundException("imap-smtp", "The mail server");
            }

            if (MissingMessageIds.Contains(message.ProviderMessageId))
            {
                throw new ProviderMessageNotFoundException("imap-smtp", "The mail server");
            }

            Moves.Add(new MoveMailOperation(message, destinationFolderProviderPath));
            return Task.FromResult(new RemoteMessageMoveResult(
                new RemoteMessageLocation(destinationFolderProviderPath, message.ProviderMessageId, 1),
                message.UidValidity ?? 1,
                1));
        }

        public Task DeleteMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool permanent,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(message.ProviderMessageId))
            {
                throw new ProviderMessageNotFoundException("imap-smtp", "The mail server");
            }

            Deletes.Add(new DeleteMailOperation(message, permanent));
            return Task.CompletedTask;
        }

        public Task SetMessageFlagsAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool? isRead,
            bool? isFlagged,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(message.ProviderMessageId))
            {
                throw new ProviderMessageNotFoundException("imap-smtp", "The mail server");
            }

            FlagSets.Add((message, isRead, isFlagged));
            return Task.CompletedTask;
        }

        public Task<bool> ContainsOperationIdentityAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            string operationIdentity,
            MessageOperationKind kind,
            CancellationToken cancellationToken) =>
            Task.FromResult(ReportOperationIdentityPresent);

        public Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            ProviderOperationFallbackCriteria criteria,
            MessageOperationKind kind,
            CancellationToken cancellationToken)
        {
            LastFallbackCriteria = criteria;
            return Task.FromResult(new ProviderOperationFallbackMatchResult(
                FallbackExactMatchCount,
                FallbackSearchComplete));
        }
    }

    private sealed class FakeSmtpGateway : ISmtpGateway
    {
        public bool FailSends { get; init; }

        public bool CancelSends { get; init; }

        public bool LoseNextSendResponse { get; set; }

        public List<SendMailRequest> Sent { get; } = [];

        public Task<SendMailResult> SendAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest request,
            CancellationToken cancellationToken)
        {
            if (CancelSends)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (FailSends)
            {
                return Task.FromResult(new SendMailResult(false, string.Empty, DateTimeOffset.UtcNow, "SMTP failed."));
            }

            Sent.Add(request);
            if (LoseNextSendResponse)
            {
                LoseNextSendResponse = false;
                throw new IOException("Connection closed after SMTP accepted the message.");
            }

            return Task.FromResult(new SendMailResult(true, "smtp-1", DateTimeOffset.UtcNow));
        }
    }

    private sealed class FakePop3Gateway : IPop3Gateway
    {
        private readonly IReadOnlyList<RemoteMessage> messages;

        public FakePop3Gateway(IReadOnlyList<RemoteMessage>? messages = null)
        {
            this.messages = messages ?? [];
        }

        public Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>(messages.Take(limit).ToArray());
    }
}
