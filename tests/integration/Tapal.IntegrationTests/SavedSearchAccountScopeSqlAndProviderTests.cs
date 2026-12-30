using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Documents;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.IntegrationTests;

public sealed class SavedSearchAccountScopeSqlAndProviderTests
{
    private static readonly JsonSerializerOptions SavedSearchJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly SavedSearchScopeTestJsonContext SavedSearchJsonContext =
        new(new JsonSerializerOptions(SavedSearchJsonOptions));

    [Fact]
    public async Task SavedSearchService_validates_legacy_schema4_schema7_schema8_and_refuses_malformed_scope_or_incomplete_shapes()
    {
        var root = Directory.CreateTempSubdirectory("tapal-saved-search-schema-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var documentPath = Path.Combine(platform.Paths.ConfigDirectory, SavedSearchService.DocumentFileName);
            var incarnation = Guid.NewGuid().ToString("N");
            var exportedAt = DateTimeOffset.Parse("2026-06-01T10:00:00Z").ToString("O");
            var migrationCount = 0;
            var service = CreateEncryptedSavedSearchService(platform, documentPath, () => migrationCount++);

            // Schema 4: accountScope present; no readOnly/draftsOnly/importance/vipContactsOnly.
            var schema4Json = $$"""
                {
                  "schemaVersion": 4,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "search-s4",
                      "name": "Board Work",
                      "searchText": "board",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "subject": "Board memo",
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "{{incarnation}}",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            SavedSearchService.ValidateRawDocument(Encoding.UTF8.GetBytes(schema4Json));
            await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, schema4Json);

            var loadedSchema4 = Assert.Single(await service.LoadAsync(CancellationToken.None));
            Assert.Equal(1, migrationCount);
            Assert.Equal("Board memo", loadedSchema4.Subject);
            Assert.Equal(new SavedSearchAccountScope("acct-work", incarnation, "Work"), loadedSchema4.AccountScope);
            Assert.Equal(MailSearchImportance.Any, loadedSchema4.Importance);
            Assert.False(loadedSchema4.VipContactsOnly);

            var migratedText = await File.ReadAllTextAsync(documentPath);
            Assert.Contains("AES-256-GCM", migratedText, StringComparison.Ordinal);
            Assert.DoesNotContain("Board memo", migratedText, StringComparison.Ordinal);
            Assert.DoesNotContain("acct-work", migratedText, StringComparison.Ordinal);

            var reloadedAfterMigration = Assert.Single(await service.LoadAsync(CancellationToken.None));
            Assert.Equal(1, migrationCount);
            Assert.Equal(loadedSchema4.AccountScope, reloadedAfterMigration.AccountScope);

            // Schema 7: importance required, omits vipContactsOnly.
            var schema7Json = $$"""
                {
                  "schemaVersion": 7,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "search-s7",
                      "name": "High Importance Work",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "High",
                      "subject": "",
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "{{incarnation}}",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            SavedSearchService.ValidateRawDocument(Encoding.UTF8.GetBytes(schema7Json));
            await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, schema7Json);

            var loadedSchema7 = Assert.Single(await service.LoadAsync(CancellationToken.None));
            Assert.Equal(2, migrationCount);
            Assert.Equal(MailSearchImportance.High, loadedSchema7.Importance);
            Assert.Equal(new SavedSearchAccountScope("acct-work", incarnation, "Work"), loadedSchema7.AccountScope);

            // Schema 8 valid: both importance and vipContactsOnly required.
            var schema8ValidJson = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "search-s8",
                      "name": "VIP Normal",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "Normal",
                      "vipContactsOnly": true,
                      "subject": "Quarterly",
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "{{incarnation}}",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            SavedSearchService.ValidateRawDocument(Encoding.UTF8.GetBytes(schema8ValidJson));
            await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, schema8ValidJson);

            var loadedSchema8 = Assert.Single(await service.LoadAsync(CancellationToken.None));
            Assert.Equal(2, migrationCount);
            Assert.Equal(MailSearchImportance.Normal, loadedSchema8.Importance);
            Assert.True(loadedSchema8.VipContactsOnly);
            Assert.Equal("Quarterly", loadedSchema8.Subject);
            Assert.Equal(new SavedSearchAccountScope("acct-work", incarnation, "Work"), loadedSchema8.AccountScope);

            // Refusals: missing fields, conflicting readOnly/unreadOnly, future schema 9, and malformed accountScope.
            var schema7MissingImportance = $$"""
                {
                  "schemaVersion": 7,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-s7",
                      "name": "Missing Importance",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "subject": ""
                    }
                  ]
                }
                """;
            var schema8MissingVip = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-s8-vip",
                      "name": "Missing VIP",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "Any",
                      "subject": ""
                    }
                  ]
                }
                """;
            var schema8ReadAndUnread = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-s8-read",
                      "name": "Both Read And Unread",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": true,
                      "readOnly": true,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "Any",
                      "vipContactsOnly": false,
                      "subject": ""
                    }
                  ]
                }
                """;
            var schema9Future = $$"""
                {
                  "schemaVersion": 9,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": []
                }
                """;

            foreach (var rawRejected in new[]
                     {
                         schema7MissingImportance,
                         schema8MissingVip,
                         schema8ReadAndUnread,
                         schema9Future
                     })
            {
                Assert.Throws<InvalidDataException>(() =>
                    SavedSearchService.ValidateRawDocument(Encoding.UTF8.GetBytes(rawRejected)));
                await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, rawRejected);
                var beforeBytes = await File.ReadAllBytesAsync(documentPath);
                await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadAsync(CancellationToken.None));
                Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(documentPath));
            }

            var malformedEmptyAccountId = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-scope-id",
                      "name": "Empty Account Id",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "Any",
                      "vipContactsOnly": false,
                      "subject": "",
                      "accountScope": {
                        "accountId": "",
                        "accountIncarnationId": "{{incarnation}}",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            var malformedBadIncarnation = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-scope-incarnation",
                      "name": "Invalid Incarnation",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "Any",
                      "vipContactsOnly": false,
                      "subject": "",
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "not-a-canonical-incarnation",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            var malformedMissingIncarnation = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-scope-empty-incarnation",
                      "name": "Missing Incarnation",
                      "searchText": "",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "importance": "Any",
                      "vipContactsOnly": false,
                      "subject": "",
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;

            foreach (var malformedScopeJson in new[]
                     {
                         malformedEmptyAccountId,
                         malformedBadIncarnation,
                         malformedMissingIncarnation
                     })
            {
                await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, malformedScopeJson);
                var beforeBytes = await File.ReadAllBytesAsync(documentPath);
                await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadAsync(CancellationToken.None));
                Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(documentPath));
            }

            Assert.Equal(2, migrationCount);
            Assert.Throws<ArgumentException>(() => SavedSearchService.Normalize(
                [
                    new SavedSearchDefinition(
                        "bad-normalize", "Bad Normalize", "", "", "", "", "",
                        null, null, null, null, false, false, false)
                    {
                        AccountScope = new SavedSearchAccountScope("acct-work", string.Empty, "Work")
                    }
                ]));
        }
        finally
        {
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task SqliteLocalMailStore_search_enforces_snapshot_incarnation_and_offsets_beyond_50000()
    {
        var root = Directory.CreateTempSubdirectory("tapal-search-scope-sql-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            var emptyIncarnation = Guid.NewGuid().ToString("N");
            var otherIncarnation = Guid.NewGuid().ToString("N");
            var replacedV1 = Guid.NewGuid().ToString("N");
            var replacedV2 = Guid.NewGuid().ToString("N");

            await store.UpsertAccountAsync(
                new MailAccount("acct-empty", "Empty Scoped", "empty@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = emptyIncarnation
                },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-other", "Other Scoped", "other@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = otherIncarnation
                },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-replaced", "Replaced Scoped", "replaced@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = replacedV1
                },
                CancellationToken.None);

            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-other", "acct-other", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                    new MailFolder("folder-replaced", "acct-replaced", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                ],
                CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-other-1",
                        "acct-other",
                        "folder-other",
                        "sender@example.test",
                        ["other@example.test"],
                        [],
                        "Other message",
                        "Other message",
                        new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-other-1",
                        ProviderMessageId: "other-1"),
                    "Other message",
                    null,
                    [],
                    [],
                    IsBodyTruncated: false),
                null,
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-replaced-v1",
                        "acct-replaced",
                        "folder-replaced",
                        "sender@example.test",
                        ["replaced@example.test"],
                        [],
                        "Replaced V1 message",
                        "Replaced V1 message",
                        new DateTimeOffset(2026, 6, 2, 9, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-replaced-v1",
                        ProviderMessageId: "rep-1"),
                    "Replaced V1 message",
                    null,
                    [],
                    [],
                    IsBodyTruncated: false),
                null,
                CancellationToken.None);

            // Genuine empty scoped account succeeds with Total == 0.
            var emptyScoped = await store.SearchAsync(
                ScopedQuery("acct-empty", emptyIncarnation),
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Equal(0, emptyScoped.Total);
            Assert.Empty(emptyScoped.Items);

            // Missing account ID or swapped incarnation throws InvalidOperationException.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SearchAsync(
                    ScopedQuery("acct-missing", emptyIncarnation),
                    new PageRequest(0, 10),
                    CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SearchAsync(
                    ScopedQuery("acct-empty", otherIncarnation),
                    new PageRequest(0, 10),
                    CancellationToken.None));

            // Direct re-upsert with a different incarnation refuses; replacing via removal + fresh account insert
            // invalidates the prior incarnation between snapshots.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.UpsertAccountAsync(
                    new MailAccount("acct-replaced", "Replaced Scoped", "replaced@example.test", MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = replacedV2
                    },
                    CancellationToken.None));

            await ReplaceAccountIncarnationInDbAsync(
                databasePath,
                "acct-replaced",
                "folder-replaced");
            await store.UpsertAccountAsync(
                new MailAccount("acct-replaced", "Replaced Scoped", "replaced@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = replacedV2
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-replaced-v2", "acct-replaced", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-replaced-v2",
                        "acct-replaced",
                        "folder-replaced-v2",
                        "sender@example.test",
                        ["replaced@example.test"],
                        [],
                        "Replaced V2 message",
                        "Replaced V2 message",
                        new DateTimeOffset(2026, 6, 3, 9, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-replaced-v2",
                        ProviderMessageId: "rep-2"),
                    "Replaced V2 message",
                    null,
                    [],
                    [],
                    IsBodyTruncated: false),
                null,
                CancellationToken.None);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SearchAsync(
                    ScopedQuery("acct-replaced", replacedV1),
                    new PageRequest(0, 10),
                    CancellationToken.None));

            var v2Result = await store.SearchAsync(
                ScopedQuery("acct-replaced", replacedV2),
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Equal(1, v2Result.Total);
            Assert.Equal("msg-replaced-v2", Assert.Single(v2Result.Items).Id);

            // Offset beyond 50,000 succeeds via SQLite LIMIT/OFFSET and returns accurate Total with empty Items.
            var beyond50k = await store.SearchAsync(
                ScopedQuery("acct-replaced", replacedV2),
                new PageRequest(50_005, 10),
                CancellationToken.None);
            Assert.Equal(1, beyond50k.Total);
            Assert.Equal(50_005, beyond50k.Offset);
            Assert.Equal(10, beyond50k.Limit);
            Assert.False(beyond50k.HasMore);
            Assert.Empty(beyond50k.Items);

            // Cancelled token throws OperationCanceledException and cleanly releases operation leases for subsequent SearchAsync.
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SearchAsync(
                    ScopedQuery("acct-replaced", replacedV2),
                    new PageRequest(0, 10),
                    canceledCts.Token));

            var afterCancel = await store.SearchAsync(
                ScopedQuery("acct-replaced", replacedV2),
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Equal(1, afterCancel.Total);
            Assert.Equal("msg-replaced-v2", Assert.Single(afterCancel.Items).Id);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Provider_search_refuses_bound_account_incarnation_before_secrets_writer_or_network_across_graph_gmail_imap_pop()
    {
        var root = Directory.CreateTempSubdirectory("tapal-provider-search-scope-").FullName;
        try
        {
            var secrets = new TrackingSecretStore();
            var innerStore = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(root, "tapal.db"),
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                secrets);
            var trackingStore = new TrackingMailStore(innerStore);
            var graphHandler = new TrackingHttpMessageHandler(GraphOkResponder);
            var gmailHandler = new TrackingHttpMessageHandler(GmailOkResponder);
            var graphClient = new GraphHttpMailClient(new HttpClient(graphHandler), new Uri("https://graph.example.test/v1.0/"));
            var gmailClient = new GmailHttpApiClient(
                new HttpClient(gmailHandler),
                new Uri("https://gmail.example.test/gmail/v1/"),
                identityHttpClient: new HttpClient(gmailHandler));
            var graphAdmission = new TrackingGraphSelectedAccountAdmission(innerStore.AccountWriter);
            var imapAdmission = new TrackingImapAccountWriterAdmission(innerStore.AccountWriter);
            var imapGateway = new TrackingImapGateway();
            var smtpGateway = new TrackingSmtpGateway();
            var pop3Gateway = new TrackingPop3Gateway();

            var graphService = new GraphMailSyncService(
                graphClient,
                trackingStore,
                secrets,
                queueCreationIdentityIssuer: graphAdmission);
            var gmailService = new GmailSyncService(
                gmailClient,
                trackingStore,
                secrets);
            var imapService = new ImapSmtpSyncService(
                imapGateway,
                smtpGateway,
                pop3Gateway,
                innerStore,
                secrets,
                accountWriterAdmission: imapAdmission);

            var graphIncarnation = Guid.NewGuid().ToString("N");
            var gmailIncarnation = Guid.NewGuid().ToString("N");
            var imapIncarnation = Guid.NewGuid().ToString("N");
            var popIncarnation = Guid.NewGuid().ToString("N");

            var graphSettings = new GraphAccountSettings(
                "acct-graph",
                "Graph",
                "reader@outlook.com",
                "graph.secret",
                MaxMessagesPerFolder: 25)
            {
                AccountIncarnationId = graphIncarnation,
                MicrosoftPrincipal = new MicrosoftOAuthPrincipal(
                    "11111111-2222-3333-4444-555555555555",
                    "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0")
            };
            var gmailSettings = new GmailAccountSettings(
                "acct-gmail",
                "Gmail",
                "reader@gmail.com",
                "gmail.secret",
                MaxMessagesPerLabel: 25)
            {
                AccountIncarnationId = gmailIncarnation,
                GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, "google-sub-reader")
            };
            var imapSettings = new ImapSmtpAccountSettings(
                "acct-imap",
                "IMAP",
                "reader@example.com",
                new MailServerEndpoint("imap.example.com", 993, MailTransportSecurity.SslTls),
                new MailServerEndpoint("smtp.example.com", 587, MailTransportSecurity.StartTls),
                Pop3: null,
                new MailCredentialReference(MailAuthenticationKind.AppPassword, "reader@example.com", "imap.secret"),
                PreferPop3Import: false,
                MaxMessagesPerFolder: 25)
            {
                AccountIncarnationId = imapIncarnation
            };
            var popSettings = imapSettings with
            {
                AccountId = "acct-pop",
                Pop3 = new MailServerEndpoint("pop.example.com", 995, MailTransportSecurity.SslTls),
                PreferPop3Import = true,
                AccountIncarnationId = popIncarnation
            };

            await secrets.SaveAsync(graphSettings.CredentialSecretName, "graph-token", CancellationToken.None);
            await secrets.SaveAsync(gmailSettings.CredentialSecretName, "gmail-token", CancellationToken.None);
            await secrets.SaveAsync(imapSettings.Credential.SecretName, "imap-password", CancellationToken.None);
            secrets.ResetCounts();
            trackingStore.ResetCounts();

            foreach (var subject in new[] { "Board packet", string.Empty })
            {
                var graphBoundQuery = ScopedQuery(graphSettings.AccountId, graphIncarnation) with { Subject = subject };
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    graphService.SyncSearchAsync(
                        graphSettings,
                        new GraphSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0),
                        graphBoundQuery,
                        CancellationToken.None));

                var gmailBoundQuery = ScopedQuery(gmailSettings.AccountId, gmailIncarnation) with { Subject = subject };
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    gmailService.SyncSearchAsync(
                        gmailSettings,
                        new GmailSyncOptions(DownloadBodies: false, BodyDownloadLimitPerLabel: 0),
                        gmailBoundQuery,
                        CancellationToken.None));

                var imapBoundQuery = ScopedQuery(imapSettings.AccountId, imapIncarnation) with { Subject = subject };
                var imapEx = await Assert.ThrowsAsync<NotSupportedException>(() =>
                    imapService.SyncSearchAsync(
                        imapSettings,
                        new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: false),
                        imapBoundQuery,
                        CancellationToken.None));
                Assert.Contains("saved local account incarnation", imapEx.Message, StringComparison.Ordinal);

                var popBoundQuery = ScopedQuery(popSettings.AccountId, popIncarnation) with { Subject = subject };
                var popFailure = await Assert.ThrowsAsync<ProviderSyncFailedException>(() =>
                    imapService.SyncSearchAsync(
                        popSettings,
                        new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: false),
                        popBoundQuery,
                        CancellationToken.None));
                Assert.IsType<NotSupportedException>(popFailure.InnerException);

                Assert.Equal(0, secrets.ReadCalls);
                Assert.Equal(0, graphHandler.RequestCount);
                Assert.Equal(0, gmailHandler.RequestCount);
                Assert.Equal(0, graphAdmission.AcquireCalls);
                Assert.Equal(0, graphAdmission.AdmitCalls);
                Assert.Equal(0, imapAdmission.AdmitCalls);
                Assert.Equal(0, imapGateway.CallCount);
                Assert.Equal(0, smtpGateway.CallCount);
                Assert.Equal(0, pop3Gateway.CallCount);
                Assert.Equal(0, trackingStore.CallCount);
                Assert.Empty(Directory.GetFileSystemEntries(root));
            }

            // Unscoped (ExpectedAccountIncarnationId = null, AccountIds = []) preserves existing builder translation and provider search dispatch.
            var unscopedQuery = new MailSearchQuery(
                Query: string.Empty,
                AccountIds: [],
                FolderId: null,
                LabelId: null,
                After: new DateOnly(2026, 6, 1),
                Before: new DateOnly(2026, 6, 30),
                UnreadOnly: true,
                FlaggedOnly: true)
            {
                HasAttachments = true
            };

            var graphTranslated = GraphSearchQueryBuilder.FromMailSearchQuery(unscopedQuery, graphSettings.AccountId);
            Assert.NotNull(graphTranslated);
            Assert.Equal(
                "receivedDateTime ge 2026-06-01T00:00:00Z and receivedDateTime lt 2026-07-01T00:00:00Z and isRead eq false and flag/flagStatus eq 'flagged' and hasAttachments eq true",
                graphTranslated.Filter);
            Assert.Null(graphTranslated.Search);

            var gmailTranslated = GmailSearchQueryBuilder.FromMailSearchQuery(unscopedQuery);
            Assert.Equal("after:2026/06/01 before:2026/07/01 is:unread is:starred has:attachment", gmailTranslated);

            var imapTranslated = ImapSearchQueryBuilder.FromMailSearchQuery(unscopedQuery);
            Assert.NotNull(imapTranslated);
            Assert.Equal(new DateOnly(2026, 6, 1), imapTranslated.After);
            Assert.Equal(new DateOnly(2026, 6, 30), imapTranslated.Before);
            Assert.True(imapTranslated.UnreadOnly);
            Assert.True(imapTranslated.FlaggedOnly);
            Assert.True(imapTranslated.HasAttachments);

            await graphService.SyncSearchAsync(
                graphSettings,
                new GraphSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0),
                unscopedQuery,
                CancellationToken.None);
            Assert.Contains(graphHandler.RequestedUris, uri =>
                uri.PathAndQuery.Contains("/messages?", StringComparison.Ordinal) &&
                Uri.UnescapeDataString(uri.Query).Contains(graphTranslated.Filter!, StringComparison.Ordinal));

            await gmailService.SyncSearchAsync(
                gmailSettings,
                new GmailSyncOptions(DownloadBodies: false, BodyDownloadLimitPerLabel: 0),
                unscopedQuery,
                CancellationToken.None);
            Assert.Contains(gmailHandler.RequestedUris, uri =>
                uri.PathAndQuery.Contains("users/me/messages?", StringComparison.Ordinal) &&
                Uri.UnescapeDataString(uri.Query).Contains($"q={gmailTranslated}", StringComparison.Ordinal));

            await imapService.SyncSearchAsync(
                imapSettings,
                new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: false),
                unscopedQuery,
                CancellationToken.None);
            var imapRequest = Assert.Single(imapGateway.SearchRequests);
            Assert.Equal(imapTranslated, imapRequest.Query);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task SqliteLocalMailStore_subject_search_filters_headers_conjoins_facets_across_pages_and_respects_fts_and_escaping()
    {
        foreach (var enableFts in new[] { false, true })
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-subj-sql-{enableFts}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "tapal.db");
            var blobRoot = Path.Combine(root, "blobs");
            try
            {
                var store = new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        dbPath,
                        blobRoot,
                        EncryptAtRest: false,
                        EnableFullTextSearch: enableFts));
                await store.InitializeAsync(CancellationToken.None);

                await store.UpsertAccountAsync(
                    new MailAccount("acct-work", "Work", "work@example.com", MailProviderKind.ImapSmtp, true),
                    CancellationToken.None);
                await store.UpsertAccountAsync(
                    new MailAccount("acct-personal", "Personal", "personal@example.com", MailProviderKind.ImapSmtp, true),
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [
                        new MailFolder("work-inbox", "acct-work", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                        new MailFolder("work-archive", "acct-work", "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                        new MailFolder("work-drafts", "acct-work", "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                        new MailFolder("personal-inbox", "acct-personal", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                    ],
                    CancellationToken.None);
                await store.UpsertLabelsAsync(
                    [
                        new MailLabel("label-vip", "acct-work", "VIP", "#1E88E5", "VIP"),
                        new MailLabel("label-other", "acct-work", "Other", "#666666", "Other")
                    ],
                    CancellationToken.None);
                await store.UpsertContactsAsync(
                    [new Contact("contact-vip", "VIP Sender", ["vip@example.com"], IsFavorite: true, SourceAccountId: "acct-work")],
                    CancellationToken.None);

                var baseTime = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

                // Seed 5 matching messages across pages (0,2), (2,2), (4,2) satisfying ALL facets.
                for (var i = 1; i <= 5; i++)
                {
                    await SeedSubjectSearchMessageAsync(
                        store,
                        accountId: "acct-work",
                        accountEmail: "work@example.com",
                        folderId: "work-inbox",
                        messageId: $"msg-match-{i}",
                        subject: $"  Quarterly Budget 100% _alpha\\beta \"quoted\" 'single' item-{i} — Übung  ",
                        from: "vip@example.com",
                        to: "work@example.com",
                        body: "Routine operational text",
                        date: baseTime.AddMinutes(-i),
                        isRead: false,
                        isFlagged: true,
                        hasAttachments: true,
                        labelId: "label-vip",
                        attachmentName: $"note-{i}.txt",
                        importanceHeader: "high",
                        uid: $"{100 + i}");
                }

                // Decoy matching sender, body, and attachment name ONLY (never Subject).
                await SeedSubjectSearchMessageAsync(
                    store,
                    accountId: "acct-work",
                    accountEmail: "work@example.com",
                    folderId: "work-inbox",
                    messageId: "msg-decoy-non-subject",
                    subject: "Unrelated weekly wrap",
                    from: "quarterly-budget@example.com",
                    to: "work@example.com",
                    body: "Quarterly Budget 100% _alpha\\beta \"quoted\" 'single' Übung",
                    date: baseTime,
                    isRead: false,
                    isFlagged: true,
                    hasAttachments: true,
                    labelId: "label-vip",
                    attachmentName: "Quarterly-Budget-100%_alpha.pdf",
                    importanceHeader: "high",
                    uid: "201");

                // Wildcard decoy verifying %, _, \ are escaped cleanly in Subject LIKE.
                await SeedSubjectSearchMessageAsync(
                    store,
                    accountId: "acct-work",
                    accountEmail: "work@example.com",
                    folderId: "work-inbox",
                    messageId: "msg-decoy-wildcard",
                    subject: "Quarterly Budget 200x Xalpha/beta \"quoted\" 'single' — Übung",
                    from: "vip@example.com",
                    to: "work@example.com",
                    body: "Routine operational text",
                    date: baseTime,
                    isRead: false,
                    isFlagged: true,
                    hasAttachments: true,
                    labelId: "label-vip",
                    attachmentName: null,
                    importanceHeader: "high",
                    uid: "202");

                // Lowercase ASCII + non-ASCII row verifying SQLite LIKE ASCII case semantics.
                await SeedSubjectSearchMessageAsync(
                    store,
                    accountId: "acct-work",
                    accountEmail: "work@example.com",
                    folderId: "work-inbox",
                    messageId: "msg-case-lower-umlaut",
                    subject: "quarterly budget 100% _alpha\\beta — übung",
                    from: "vip@example.com",
                    to: "work@example.com",
                    body: "Routine text",
                    date: baseTime.AddMinutes(-20),
                    isRead: false,
                    isFlagged: false,
                    hasAttachments: false,
                    labelId: "label-vip",
                    attachmentName: null,
                    importanceHeader: "normal",
                    uid: "203");

                // Near-misses failing ONE facet at a time (account, folder, label, read, flag, attachment, importance, vip, date, drafts).
                await SeedSubjectSearchMessageAsync(
                    store, "acct-personal", "personal@example.com", "personal-inbox", "msg-miss-acct",
                    "Quarterly Budget match", "vip@example.com", "personal@example.com", "Body", baseTime,
                    false, true, true, null, null, "high", "301");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-archive", "msg-miss-folder",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime,
                    false, true, true, "label-vip", null, "high", "302");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-label",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime,
                    false, true, true, "label-other", null, "high", "303");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-read",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime,
                    true, true, true, "label-vip", null, "high", "304");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-flag",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime,
                    false, false, true, "label-vip", null, "high", "305");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-attach",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime,
                    false, true, false, "label-vip", null, "high", "306");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-imp",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime,
                    false, true, true, "label-vip", null, "normal", "307");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-vip",
                    "Quarterly Budget match", "nonvip@example.com", "work@example.com", "Body", baseTime,
                    false, true, true, "label-vip", null, "high", "308");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-inbox", "msg-miss-date",
                    "Quarterly Budget match", "vip@example.com", "work@example.com", "Body", baseTime.AddDays(-5),
                    false, true, true, "label-vip", null, "high", "309");
                await SeedSubjectSearchMessageAsync(
                    store, "acct-work", "work@example.com", "work-drafts", "msg-draft-subj",
                    "Quarterly Budget draft", "vip@example.com", "work@example.com", "Body", baseTime,
                    false, true, true, "label-vip", null, "high", "310");

                // 1) Subject-only excludes sender/body/attachment-only decoy and honors literal %, _, \, quotes, whitespace trim.
                var literalResult = await store.SearchAsync(
                    EmptyQuery() with { Subject = "  100% _alpha\\beta \"quoted\" 'single'  " },
                    new PageRequest(0, 20),
                    CancellationToken.None);
                Assert.Equal(5, literalResult.Total);
                Assert.All(literalResult.Items, m => Assert.StartsWith("msg-match-", m.Id, StringComparison.Ordinal));
                Assert.DoesNotContain(literalResult.Items, m => m.Id == "msg-decoy-non-subject");
                Assert.DoesNotContain(literalResult.Items, m => m.Id == "msg-decoy-wildcard");

                // 2) SQLite LIKE ASCII case-insensitivity vs non-ASCII exactness.
                var asciiCaseResult = await store.SearchAsync(
                    EmptyQuery() with { Subject = "BUDGET" },
                    new PageRequest(0, 50),
                    CancellationToken.None);
                Assert.Contains(asciiCaseResult.Items, m => m.Id == "msg-case-lower-umlaut");
                Assert.Contains(asciiCaseResult.Items, m => m.Id == "msg-match-1");
                Assert.DoesNotContain(asciiCaseResult.Items, m => m.Id == "msg-decoy-non-subject");

                var nonAsciiUpperResult = await store.SearchAsync(
                    EmptyQuery() with { Subject = "Übung" },
                    new PageRequest(0, 50),
                    CancellationToken.None);
                Assert.Contains(nonAsciiUpperResult.Items, m => m.Id == "msg-match-1");
                Assert.DoesNotContain(nonAsciiUpperResult.Items, m => m.Id == "msg-case-lower-umlaut");

                // 3) Full facet conjunction applies to BOTH Total and every page across PageSize=2.
                var conjoinedQuery = new MailSearchQuery(
                    Query: string.Empty,
                    AccountIds: ["acct-work"],
                    FolderId: "work-inbox",
                    LabelId: "label-vip",
                    After: new DateOnly(2026, 6, 9),
                    Before: new DateOnly(2026, 6, 11),
                    UnreadOnly: true,
                    FlaggedOnly: true)
                {
                    Subject = "  Quarterly Budget 100% _alpha\\beta \"quoted\" 'single'  ",
                    From = "vip@example.com",
                    To = "work@example.com",
                    HasAttachments = true,
                    Importance = MailSearchImportance.High,
                    VipContactsOnly = true
                };

                var p0 = await store.SearchAsync(conjoinedQuery, new PageRequest(0, 2), CancellationToken.None);
                var p1 = await store.SearchAsync(conjoinedQuery, new PageRequest(2, 2), CancellationToken.None);
                var p2 = await store.SearchAsync(conjoinedQuery, new PageRequest(4, 2), CancellationToken.None);

                Assert.Equal(5, p0.Total);
                Assert.Equal(5, p1.Total);
                Assert.Equal(5, p2.Total);
                Assert.Equal(2, p0.Items.Count);
                Assert.Equal(2, p1.Items.Count);
                Assert.Single(p2.Items);
                var allPagedIds = p0.Items.Concat(p1.Items).Concat(p2.Items).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                Assert.Equal(5, allPagedIds.Count);
                for (var i = 1; i <= 5; i++)
                {
                    Assert.Contains($"msg-match-{i}", allPagedIds);
                }

                // 4) DraftsOnly + ReadOnly conjoin with Subject cleanly.
                var draftsOnlyResult = await store.SearchAsync(
                    EmptyQuery() with { Subject = "Quarterly Budget", AccountIds = ["acct-work"], DraftsOnly = true },
                    new PageRequest(0, 10),
                    CancellationToken.None);
                var draftHit = Assert.Single(draftsOnlyResult.Items);
                Assert.Equal("msg-draft-subj", draftHit.Id);

                var readOnlyResult = await store.SearchAsync(
                    EmptyQuery() with { Subject = "Quarterly Budget", AccountIds = ["acct-work"], ReadOnly = true },
                    new PageRequest(0, 10),
                    CancellationToken.None);
                var readHit = Assert.Single(readOnlyResult.Items);
                Assert.Equal("msg-miss-read", readHit.Id);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                DeleteDirectorySafe(root);
            }
        }
    }

    [Fact]
    public async Task Subject_saved_searches_preserve_or_omit_versioned_fields_refuse_unknown_schemas_and_capture_without_widening()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-subj-schema-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var documentPath = Path.Combine(platform.Paths.ConfigDirectory, SavedSearchService.DocumentFileName);
            var incarnation = Guid.NewGuid().ToString("N");
            var exportedAt = DateTimeOffset.Parse("2026-06-01T10:00:00Z").ToString("O");
            var service = CreateEncryptedSavedSearchService(platform, documentPath);

            // A) Schemas 1, 2, 3: Subject preserved/trimmed; AccountScope/Importance/VipContactsOnly absent/false.
            foreach (var schema in new[] { 1, 2, 3 })
            {
                var json = $$"""
                    {
                      "schemaVersion": {{schema}},
                      "exportedAtUtc": "{{exportedAt}}",
                      "searches": [
                        {
                          "id": "s-{{schema}}",
                          "name": "Schema {{schema}}",
                          "searchText": "",
                          "subject": "  Weekly Status  ",
                          "from": "",
                          "to": "",
                          "after": "",
                          "before": "",
                          "folderId": null,
                          "folderName": null,
                          "labelId": null,
                          "labelName": null,
                          "unreadOnly": false,
                          "flaggedOnly": false,
                          "hasAttachments": false
                        }
                      ]
                    }
                    """;
                SavedSearchService.ValidateRawDocument(Encoding.UTF8.GetBytes(json));
                await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, json);
                var loaded = Assert.Single(await service.LoadAsync(CancellationToken.None));
                Assert.Equal("Weekly Status", loaded.Subject);
                Assert.Null(loaded.AccountScope);
                Assert.Equal(MailSearchImportance.Any, loaded.Importance);
                Assert.False(loaded.VipContactsOnly);

                // ProfileTransferDocumentArchiveCodec roundtrip preserves Subject and omits schema 7/8 fields.
                var archiveEntry = await RoundTripSavedSearchArchiveAsync(json, schema);
                Assert.True(archiveEntry.RequiresFreshUserIntentAndConsent);
                Assert.Equal(schema, archiveEntry.SourceSchemaVersion);
                var searchesField = Assert.Single(archiveEntry.Content.Fields, f => f.Name == "searches").Value;
                var firstRow = Assert.Single(searchesField.Items);
                Assert.Equal("  Weekly Status  ", Assert.Single(firstRow.Fields, f => f.Name == "subject").Value.Text);
                Assert.DoesNotContain(firstRow.Fields, f => f.Name == "importance");
                Assert.DoesNotContain(firstRow.Fields, f => f.Name == "vipContactsOnly");
            }

            // B) Schemas 4, 7, 8 roundtrip in codec preserving AccountScope, Importance (7/8), VipContactsOnly (8).
            var schema4Archive = $$"""
                {
                  "schemaVersion": 4,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "s-4",
                      "name": "Schema 4",
                      "searchText": "",
                      "subject": "Board Packet",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "{{incarnation}}",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            var decoded4 = await RoundTripSavedSearchArchiveAsync(schema4Archive, 4);
            var row4 = Assert.Single(Assert.Single(decoded4.Content.Fields, f => f.Name == "searches").Value.Items);
            Assert.Equal("Board Packet", Assert.Single(row4.Fields, f => f.Name == "subject").Value.Text);
            Assert.Contains(row4.Fields, f => f.Name == "accountScope");
            Assert.DoesNotContain(row4.Fields, f => f.Name == "importance");
            Assert.DoesNotContain(row4.Fields, f => f.Name == "vipContactsOnly");

            var schema7Archive = $$"""
                {
                  "schemaVersion": 7,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "s-7",
                      "name": "Schema 7",
                      "searchText": "",
                      "subject": "Executive Brief",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "importance": "High",
                      "accountScope": null
                    }
                  ]
                }
                """;
            var decoded7 = await RoundTripSavedSearchArchiveAsync(schema7Archive, 7);
            var row7 = Assert.Single(Assert.Single(decoded7.Content.Fields, f => f.Name == "searches").Value.Items);
            Assert.Equal("Executive Brief", Assert.Single(row7.Fields, f => f.Name == "subject").Value.Text);
            Assert.Equal("High", Assert.Single(row7.Fields, f => f.Name == "importance").Value.Text);
            Assert.DoesNotContain(row7.Fields, f => f.Name == "vipContactsOnly");

            var schema8Archive = $$"""
                {
                  "schemaVersion": 8,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "s-8",
                      "name": "Schema 8",
                      "searchText": "",
                      "subject": "VIP Audit",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "importance": "High",
                      "vipContactsOnly": true,
                      "accountScope": {
                        "accountId": "acct-work",
                        "accountIncarnationId": "{{incarnation}}",
                        "displayName": "Work"
                      }
                    }
                  ]
                }
                """;
            var decoded8 = await RoundTripSavedSearchArchiveAsync(schema8Archive, 8);
            var row8 = Assert.Single(Assert.Single(decoded8.Content.Fields, f => f.Name == "searches").Value.Items);
            Assert.Equal("VIP Audit", Assert.Single(row8.Fields, f => f.Name == "subject").Value.Text);
            Assert.Equal("High", Assert.Single(row8.Fields, f => f.Name == "importance").Value.Text);
            Assert.True(Assert.Single(row8.Fields, f => f.Name == "vipContactsOnly").Value.Boolean);

            // C) Refuse unknown schema (9), pre-schema importance/vipContactsOnly, overlong/null Subject, and extra unknown members.
            var unknownSchema9 = schema8Archive.Replace("\"schemaVersion\": 8", "\"schemaVersion\": 9", StringComparison.Ordinal);
            var overlongSubject = new string('s', MailSearchQuery.MaximumSubjectCharacters + 1);
            var schema8TooLongSubject = schema8Archive.Replace("\"VIP Audit\"", $"\"{overlongSubject}\"", StringComparison.Ordinal);
            var schema8NullSubject = schema8Archive.Replace("\"VIP Audit\"", "null", StringComparison.Ordinal);
            var schema6WithImportance = $$"""
                {
                  "schemaVersion": 6,
                  "exportedAtUtc": "{{exportedAt}}",
                  "searches": [
                    {
                      "id": "bad-s6",
                      "name": "Bad S6",
                      "searchText": "",
                      "subject": "Subj",
                      "from": "",
                      "to": "",
                      "after": "",
                      "before": "",
                      "folderId": null,
                      "folderName": null,
                      "labelId": null,
                      "labelName": null,
                      "unreadOnly": false,
                      "flaggedOnly": false,
                      "hasAttachments": false,
                      "readOnly": false,
                      "draftsOnly": false,
                      "importance": "High",
                      "accountScope": null
                    }
                  ]
                }
                """;

            foreach (var invalidRaw in new[] { unknownSchema9, schema6WithImportance })
            {
                Assert.ThrowsAny<Exception>(() => SavedSearchService.ValidateRawDocument(Encoding.UTF8.GetBytes(invalidRaw)));
            }

            foreach (var invalidDoc in new[] { unknownSchema9, schema8TooLongSubject, schema8NullSubject, schema6WithImportance })
            {
                await WriteEncryptedSavedSearchEnvelopeAsync(platform.SecretStore, documentPath, invalidDoc);
                await Assert.ThrowsAnyAsync<Exception>(() => service.LoadAsync(CancellationToken.None));
            }

            await Assert.ThrowsAnyAsync<Exception>(() => RoundTripSavedSearchArchiveAsync(unknownSchema9, 9));
            await Assert.ThrowsAnyAsync<Exception>(() => RoundTripSavedSearchArchiveAsync(schema6WithImportance, 6));

            // D) Live ProfileDocumentCapture.CreateConfigured captures schema 8 Subject + Importance + VipContactsOnly without widening authority.
            var appRoot = Path.Combine(root, "capture-app");
            var profileRoot = Path.Combine(appRoot, "profiles-v1", "default");
            Directory.CreateDirectory(appRoot);
            Directory.CreateDirectory(profileRoot);
            var capturePlatform = new LocalDevelopmentPlatformServices(profileRoot, false, false);
            var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
            var bindings = ProfileDocumentMutationOwnership.CreateBindings(domain);
            ProfileDocumentCapture? documentCapture = null;
            SqliteLocalMailStore? captureMailStore = null;
            try
            {
                ProfileDocumentMutationOwnership.ConfigurePrivatePreferenceConstructors(capturePlatform, domain, bindings);
                captureMailStore = new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        Path.Combine(capturePlatform.Paths.DataDirectory, "tapal.db"),
                        Path.Combine(capturePlatform.Paths.DataDirectory, "blobs"),
                        EncryptAtRest: false,
                        EnableFullTextSearch: false));
                captureMailStore.BindProfileMutationDomain(domain);

                var owners = new List<ProfileDocumentOwnerBinding>(48);
                SavedSearchStore? liveSavedSearchStore = null;

                ProfileDocumentOwnerBinding BindOwner(object instance)
                {
                    var participant = domain.BindParticipant(instance, ProfileMutationFamily.PrivateDocument);
                    bindings.BindOwner(instance, participant);
                    return new ProfileDocumentOwnerBinding(instance, participant);
                }

                owners.Add(BindOwner(new AccountConfigurationStore(capturePlatform)));
                owners.Add(BindOwner(new AccountHealthNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new AppearancePreferenceService(capturePlatform)));
                owners.Add(BindOwner(new CalendarReminderNotificationService(capturePlatform)));
                owners.Add(BindOwner(new CleaningAssistantRunStore(capturePlatform)));
                owners.Add(BindOwner(new CleaningOperationBatchStore(capturePlatform)));
                owners.Add(BindOwner(new CleaningPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new CleaningUnsubscribeHistoryStore(capturePlatform)));
                owners.Add(BindOwner(new CleanupOutcomeNotificationStateStore(capturePlatform)));

                var composerRecovery = new ComposerRecoveryService(capturePlatform);
                var composerBinding = BindOwner(composerRecovery);
                composerRecovery.ConfigureAttachmentLifetime(domain, composerBinding.Participant);
                owners.Add(composerBinding);

                owners.Add(BindOwner(new ComposerTemplateService(capturePlatform)));

                var journalUnfinished = new JournalUnfinishedWorkService(capturePlatform);
                var journalBinding = BindOwner(journalUnfinished);
                journalUnfinished.ConfigureConditionalDocument(domain, journalBinding.Participant);
                owners.Add(journalBinding);

                var taskUnfinished = new TaskUnfinishedWorkService(capturePlatform);
                var taskBinding = BindOwner(taskUnfinished);
                taskUnfinished.ConfigureConditionalDocument(domain, taskBinding.Participant);
                owners.Add(taskBinding);

                var calendarUnfinished = new CalendarUnfinishedWorkService(capturePlatform);
                var calendarBinding = BindOwner(calendarUnfinished);
                calendarUnfinished.ConfigureConditionalDocument(domain, calendarBinding.Participant);
                owners.Add(calendarBinding);

                var settingsIdentityUnfinished = new SettingsIdentityUnfinishedWorkService(capturePlatform);
                var settingsIdentityBinding = BindOwner(settingsIdentityUnfinished);
                settingsIdentityUnfinished.ConfigureConditionalDocument(domain, settingsIdentityBinding.Participant);
                owners.Add(settingsIdentityBinding);

                var settingsSenderUnfinished = new SettingsSenderUnfinishedWorkService(capturePlatform);
                var settingsSenderBinding = BindOwner(settingsSenderUnfinished);
                settingsSenderUnfinished.ConfigureConditionalDocument(domain, settingsSenderBinding.Participant);
                owners.Add(settingsSenderBinding);

                var undoSendUnfinished = new UndoSendWindowUnfinishedWorkService(capturePlatform);
                var undoSendBinding = BindOwner(undoSendUnfinished);
                undoSendUnfinished.ConfigureConditionalDocument(domain, undoSendBinding.Participant);
                owners.Add(undoSendBinding);

                var settingsNotificationUnfinished = new SettingsNotificationUnfinishedWorkService(capturePlatform);
                var settingsNotificationBinding = BindOwner(settingsNotificationUnfinished);
                settingsNotificationUnfinished.ConfigureConditionalDocument(domain, settingsNotificationBinding.Participant);
                owners.Add(settingsNotificationBinding);

                var reminderDefaultsUnfinished = new MailReminderDefaultsUnfinishedWorkService(capturePlatform);
                var reminderDefaultsBinding = BindOwner(reminderDefaultsUnfinished);
                reminderDefaultsUnfinished.ConfigureConditionalDocument(domain, reminderDefaultsBinding.Participant);
                owners.Add(reminderDefaultsBinding);

                var replyDeadlineUnfinished = new ReplyDeadlineUnfinishedWorkService(capturePlatform);
                var replyDeadlineBinding = BindOwner(replyDeadlineUnfinished);
                replyDeadlineUnfinished.ConfigureConditionalDocument(domain, replyDeadlineBinding.Participant);
                owners.Add(replyDeadlineBinding);

                var rulesEditorUnfinished = new MailRulesEditorUnfinishedWorkService(capturePlatform);
                var rulesEditorBinding = BindOwner(rulesEditorUnfinished);
                rulesEditorUnfinished.ConfigureConditionalDocument(domain, rulesEditorBinding.Participant);
                owners.Add(rulesEditorBinding);

                var templateMetaUnfinished = new ComposerTemplateMetadataUnfinishedWorkService(capturePlatform);
                var templateMetaBinding = BindOwner(templateMetaUnfinished);
                templateMetaUnfinished.ConfigureConditionalDocument(domain, templateMetaBinding.Participant);
                owners.Add(templateMetaBinding);

                var accountSetupUnfinished = new AccountSetupUnfinishedWorkService(capturePlatform);
                var accountSetupBinding = BindOwner(accountSetupUnfinished);
                accountSetupUnfinished.ConfigureConditionalDocument(domain, accountSetupBinding.Participant);
                owners.Add(accountSetupBinding);

                owners.Add(BindOwner(new ContactMergeResolutionStore(capturePlatform)));
                owners.Add(BindOwner(new DailyBriefNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new DailyBriefPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new HelperAccessPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new ImportRunOutcomeStore(capturePlatform)));
                owners.Add(BindOwner(new LocalIdentityStore(capturePlatform)));
                owners.Add(BindOwner(new LocalModelRuntimeService(capturePlatform)));
                owners.Add(BindOwner(new LocalTaskStore(capturePlatform)));
                owners.Add(BindOwner(new MailReminderPreferenceService(capturePlatform)));

                var mailReminder = new MailReminderService(capturePlatform);
                var mailReminderBinding = BindOwner(mailReminder);
                captureMailStore.BindGraphTrackedSendHistory(
                    domain, mailReminderBinding.Participant, mailReminder,
                    mailReminder.CreateGraphTrackedSendHistoryReceiver(domain, mailReminderBinding.Participant));
                owners.Add(mailReminderBinding);

                owners.Add(BindOwner(new MailRuleService(capturePlatform)));
                owners.Add(BindOwner(new MailViewingPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new NotificationPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new NotificationReceiptStore(capturePlatform)));
                owners.Add(BindOwner(new OnboardingStateStore(capturePlatform)));
                owners.Add(BindOwner(new PriorityPersonNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new RightRailModulePreferenceService(capturePlatform)));

                liveSavedSearchStore = new SavedSearchStore(capturePlatform);
                owners.Add(BindOwner(liveSavedSearchStore));

                owners.Add(BindOwner(new SecurityAttentionNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new SendDraftAttentionNotificationStateStore(capturePlatform)));
                owners.Add(BindOwner(new SenderPreferenceService(capturePlatform)));
                owners.Add(BindOwner(new ShellLayoutPreferenceService(capturePlatform)));
                owners.Add(ProfileDocumentCapture.CreateActualLabelDraftOwner(capturePlatform, domain, bindings));
                _ = new InboxModePreferenceService(capturePlatform);
                _ = new UndoSendWindowPreferenceService(capturePlatform);
                owners.AddRange(ProfileDocumentMutationOwnership.GetActualPrivatePreferenceOwners(capturePlatform, bindings));

                documentCapture = ProfileDocumentCapture.CreateConfigured(capturePlatform, domain, owners);
                await captureMailStore.InitializeAsync(CancellationToken.None);

                var liveSavedSearch = new SavedSearchDefinition(
                    Id: "live-s8",
                    Name: "Live Capture Subject",
                    SearchText: string.Empty,
                    From: string.Empty,
                    To: string.Empty,
                    After: string.Empty,
                    Before: string.Empty,
                    FolderId: null,
                    FolderName: null,
                    LabelId: null,
                    LabelName: null,
                    UnreadOnly: false,
                    FlaggedOnly: false,
                    HasAttachments: false)
                {
                    Subject = "Audit Trail",
                    Importance = MailSearchImportance.High,
                    VipContactsOnly = true,
                    AccountScope = new SavedSearchAccountScope("acct-work", incarnation, "Work")
                };
                await liveSavedSearchStore.SaveAsync([liveSavedSearch], CancellationToken.None);

                int? capturedSchemaVersion = null;
                string? capturedText = null;
                await using (var pause = await domain.PauseWritersAsync(CancellationToken.None))
                {
                    await documentCapture.CaptureAsync(
                        pause,
                        (snapshot, _) =>
                        {
                            var fact = Assert.Single(snapshot.Documents, d => d.RelativeName == "config/tapal-saved-searches.json");
                            capturedSchemaVersion = fact.SourceSchemaVersion;
                            capturedText = Encoding.UTF8.GetString(fact.LogicalPayload.Span);
                            return Task.CompletedTask;
                        },
                        CancellationToken.None);
                }

                Assert.Equal(SavedSearchStore.CurrentSchemaVersion, capturedSchemaVersion);
                Assert.NotNull(capturedText);
                Assert.Contains("Audit Trail", capturedText!, StringComparison.Ordinal);
                Assert.Contains("vipContactsOnly", capturedText!, StringComparison.Ordinal);
                Assert.Contains("importance", capturedText!, StringComparison.Ordinal);

                var contactsAfterCapture = await captureMailStore.ListContactsAsync(new ContactQuery(string.Empty, 10), new PageRequest(0, 10), CancellationToken.None);
                Assert.Empty(contactsAfterCapture.Items);
            }
            finally
            {
                if (documentCapture is not null)
                {
                    await documentCapture.CloseProfileDocumentCaptureAsync();
                }

                await bindings.CloseProfileDocumentBindingsAsync();
                await domain.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Provider_search_refuses_nonempty_subject_before_secrets_writer_or_network_and_preserves_empty_subject_across_providers()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-subj-provider-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var secrets = new TrackingSecretStore();
            var innerStore = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(root, "tapal.db"),
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                secrets);
            var trackingStore = new TrackingMailStore(innerStore);
            var graphHandler = new TrackingHttpMessageHandler(GraphOkResponder);
            var gmailHandler = new TrackingHttpMessageHandler(GmailOkResponder);
            var graphClient = new GraphHttpMailClient(new HttpClient(graphHandler), new Uri("https://graph.example.test/v1.0/"));
            var gmailClient = new GmailHttpApiClient(
                new HttpClient(gmailHandler),
                new Uri("https://gmail.example.test/gmail/v1/"),
                identityHttpClient: new HttpClient(gmailHandler));
            var graphAdmission = new TrackingGraphSelectedAccountAdmission(innerStore.AccountWriter);
            var imapAdmission = new TrackingImapAccountWriterAdmission(innerStore.AccountWriter);
            var imapGateway = new TrackingImapGateway();
            var smtpGateway = new TrackingSmtpGateway();
            var pop3Gateway = new TrackingPop3Gateway();

            var graphService = new GraphMailSyncService(
                graphClient,
                trackingStore,
                secrets,
                queueCreationIdentityIssuer: graphAdmission);
            var gmailService = new GmailSyncService(
                gmailClient,
                trackingStore,
                secrets);
            var imapService = new ImapSmtpSyncService(
                imapGateway,
                smtpGateway,
                pop3Gateway,
                innerStore,
                secrets,
                accountWriterAdmission: imapAdmission);

            var graphSettings = new GraphAccountSettings(
                "acct-graph",
                "Graph",
                "reader@outlook.com",
                "graph.secret",
                MaxMessagesPerFolder: 25)
            {
                AccountIncarnationId = Guid.NewGuid().ToString("N"),
                MicrosoftPrincipal = new MicrosoftOAuthPrincipal(
                    "11111111-2222-3333-4444-555555555555",
                    "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0")
            };
            var gmailSettings = new GmailAccountSettings(
                "acct-gmail",
                "Gmail",
                "reader@gmail.com",
                "gmail.secret",
                MaxMessagesPerLabel: 25)
            {
                AccountIncarnationId = Guid.NewGuid().ToString("N"),
                GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, "google-sub-reader")
            };
            var imapSettings = new ImapSmtpAccountSettings(
                "acct-imap",
                "IMAP",
                "reader@example.com",
                new MailServerEndpoint("imap.example.com", 993, MailTransportSecurity.SslTls),
                new MailServerEndpoint("smtp.example.com", 587, MailTransportSecurity.StartTls),
                Pop3: null,
                new MailCredentialReference(MailAuthenticationKind.AppPassword, "reader@example.com", "imap.secret"),
                PreferPop3Import: false,
                MaxMessagesPerFolder: 25)
            {
                AccountIncarnationId = Guid.NewGuid().ToString("N")
            };
            var popSettings = imapSettings with
            {
                AccountId = "acct-pop",
                AccountIncarnationId = Guid.NewGuid().ToString("N"),
                Pop3 = new MailServerEndpoint("pop.example.com", 995, MailTransportSecurity.SslTls),
                PreferPop3Import = true
            };

            foreach (var subject in new[] { "Quarterly Budget", "  Budget  " })
            {
                var graphSubjectQuery = EmptyQuery() with
                {
                    UnreadOnly = true,
                    Subject = subject
                };
                var subjectQuery = new MailSearchQuery(
                    Query: "budget",
                    AccountIds: [],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false)
                {
                    Subject = subject
                };

                var graphBuilderFailure = Assert.Throws<NotSupportedException>(() => GraphSearchQueryBuilder.FromMailSearchQuery(graphSubjectQuery));
                Assert.Contains("subject", graphBuilderFailure.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Throws<NotSupportedException>(() => GmailSearchQueryBuilder.FromMailSearchQuery(subjectQuery));
                Assert.Throws<NotSupportedException>(() => ImapSearchQueryBuilder.FromMailSearchQuery(subjectQuery));

                secrets.ResetCounts();
                trackingStore.ResetCounts();

                var graphSyncFailure = await Assert.ThrowsAsync<NotSupportedException>(() =>
                    graphService.SyncSearchAsync(
                        graphSettings,
                        new GraphSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0),
                        graphSubjectQuery,
                        CancellationToken.None));
                Assert.Contains("subject", graphSyncFailure.Message, StringComparison.OrdinalIgnoreCase);
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    gmailService.SyncSearchAsync(
                        gmailSettings,
                        new GmailSyncOptions(DownloadBodies: false, BodyDownloadLimitPerLabel: 0),
                        subjectQuery,
                        CancellationToken.None));
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    imapService.SyncSearchAsync(
                        imapSettings,
                        new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: false),
                        subjectQuery,
                        CancellationToken.None));
                var popFailure = await Assert.ThrowsAsync<ProviderSyncFailedException>(() =>
                    imapService.SyncSearchAsync(
                        popSettings,
                        new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: false),
                        subjectQuery,
                        CancellationToken.None));
                Assert.IsType<NotSupportedException>(popFailure.InnerException);

                Assert.Equal(0, secrets.ReadCalls);
                Assert.Equal(0, graphHandler.RequestCount);
                Assert.Equal(0, gmailHandler.RequestCount);
                Assert.Equal(0, graphAdmission.AcquireCalls);
                Assert.Equal(0, graphAdmission.AdmitCalls);
                Assert.Equal(0, imapAdmission.AdmitCalls);
                Assert.Equal(0, imapGateway.CallCount);
                Assert.Equal(0, pop3Gateway.CallCount);
                Assert.Equal(0, trackingStore.CallCount);
            }

            await secrets.SaveAsync("graph.secret", "graph-token", CancellationToken.None);
            await secrets.SaveAsync("gmail.secret", "gmail-token", CancellationToken.None);
            await secrets.SaveAsync("imap.secret", "imap-token", CancellationToken.None);

            foreach (var emptyOrWhitespaceSubject in new[] { string.Empty, "   " })
            {
                var graphEmptyQuery = EmptyQuery() with
                {
                    UnreadOnly = true,
                    Subject = emptyOrWhitespaceSubject
                };
                var emptyQuery = new MailSearchQuery(
                    Query: "budget",
                    AccountIds: [],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false)
                {
                    Subject = emptyOrWhitespaceSubject
                };

                var expectedGraph = GraphSearchQueryBuilder.FromMailSearchQuery(EmptyQuery() with { UnreadOnly = true });
                var expectedGmail = GmailSearchQueryBuilder.FromMailSearchQuery(EmptyQuery() with { Query = "budget" });
                var expectedImap = ImapSearchQueryBuilder.FromMailSearchQuery(EmptyQuery() with { Query = "budget" });

                Assert.Equal(expectedGraph, GraphSearchQueryBuilder.FromMailSearchQuery(graphEmptyQuery));
                Assert.Equal(expectedGmail, GmailSearchQueryBuilder.FromMailSearchQuery(emptyQuery));
                Assert.Equal(expectedImap, ImapSearchQueryBuilder.FromMailSearchQuery(emptyQuery));

                await graphService.SyncSearchAsync(
                    graphSettings,
                    new GraphSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0),
                    graphEmptyQuery,
                    CancellationToken.None);
                await gmailService.SyncSearchAsync(
                    gmailSettings,
                    new GmailSyncOptions(DownloadBodies: false, BodyDownloadLimitPerLabel: 0),
                    emptyQuery,
                    CancellationToken.None);
                imapGateway.SearchRequests.Clear();
                await imapService.SyncSearchAsync(
                    imapSettings,
                    new ImapSmtpSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0, UseIdleWhenAvailable: false),
                    emptyQuery,
                    CancellationToken.None);
                Assert.Equal(expectedImap, Assert.Single(imapGateway.SearchRequests).Query);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private static MailSearchQuery EmptyQuery() =>
        new(
            Query: string.Empty,
            AccountIds: [],
            FolderId: null,
            LabelId: null,
            After: null,
            Before: null,
            UnreadOnly: false,
            FlaggedOnly: false);

    private static async Task SeedSubjectSearchMessageAsync(
        SqliteLocalMailStore store,
        string accountId,
        string accountEmail,
        string folderId,
        string messageId,
        string subject,
        string from,
        string to,
        string body,
        DateTimeOffset date,
        bool isRead,
        bool isFlagged,
        bool hasAttachments,
        string? labelId,
        string? attachmentName,
        string? importanceHeader,
        string uid)
    {
        var message = new MailMessage(
            Summary: new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: folderId,
                From: from,
                To: [to],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: date,
                IsRead: isRead,
                IsFlagged: isFlagged,
                HasAttachments: hasAttachments,
                ThreadId: $"thread-{messageId}",
                ProviderMessageId: uid),
            PlainTextBody: body,
            HtmlBody: $"<p>{body}</p>",
            Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
            Attachments: [],
            IsBodyTruncated: false);

        await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
        if (labelId is not null)
        {
            await store.UpsertMessageLabelsAsync(messageId, [labelId], CancellationToken.None);
        }

        if (importanceHeader is not null)
        {
            const string boundary = "tapal-subj-search-boundary";
            var rawMime = attachmentName is null
                ? $"From: {from}\r\n" +
                  $"To: {to}\r\n" +
                  $"Subject: {subject}\r\n" +
                  $"Importance: {importanceHeader}\r\n" +
                  $"\r\n{body}\r\n"
                : $"MIME-Version: 1.0\r\n" +
                  $"From: {from}\r\n" +
                  $"To: {to}\r\n" +
                  $"Subject: {subject}\r\n" +
                  $"Importance: {importanceHeader}\r\n" +
                  $"Content-Type: multipart/mixed; boundary=\"{boundary}\"\r\n" +
                  $"\r\n--{boundary}\r\n" +
                  $"Content-Type: text/plain; charset=utf-8\r\n" +
                  $"\r\n{body}\r\n" +
                  $"--{boundary}\r\n" +
                  $"Content-Type: application/pdf; name=\"{attachmentName}\"\r\n" +
                  $"Content-Disposition: attachment; filename=\"{attachmentName}\"\r\n" +
                  $"Content-Transfer-Encoding: base64\r\n" +
                  $"\r\n{Convert.ToBase64String(Encoding.UTF8.GetBytes("Quarterly Budget attachment content"))}\r\n" +
                  $"--{boundary}--\r\n";
            var mailboxPath = folderId switch
            {
                "work-archive" => "Archive",
                "work-drafts" => "Drafts",
                _ => "INBOX"
            };
            var loc = new RemoteMessageLocation(mailboxPath, uid, 1);
            await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(message, loc, null, CancellationToken.None);
            var admission = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                new ProviderContentFetchRequest(accountId, messageId, folderId, ProviderContentFetchRoute.Imap, uid, loc),
                CancellationToken.None);
            Assert.NotNull(admission.Ticket);
            using var content = await Tapal.Mime.OwnedProviderContent.ParseAsync(Encoding.UTF8.GetBytes(rawMime), CancellationToken.None);
            using var write = await Tapal.Mime.OwnedProviderContentWrite.CreateAsync(content, CancellationToken.None);
            await ((IProviderContentPublicationStore)store).ReplaceProviderContentAsync(
                accountId,
                admission.Ticket!.Token,
                write.Payload,
                CancellationToken.None);
        }
        else if (attachmentName is not null)
        {
            await store.SaveAttachmentAsync(
                messageId,
                attachmentName,
                "application/pdf",
                new MemoryStream(Encoding.UTF8.GetBytes("Quarterly Budget attachment content")),
                CancellationToken.None);
        }
    }

    private static async Task<ProfileTransferDocumentArchiveEntry> RoundTripSavedSearchArchiveAsync(string json, int schema)
    {
        await using var writerOwner = new ProfileTransferDocumentProjection(_ => { }, _ => { }, _ => { });
        var utf8 = Encoding.UTF8.GetBytes(json);
        var entry = writerOwner.RunCapture(() => ProfileTransferDocumentArchiveCodec.ProjectCapturedUtf8(
            writerOwner,
            new ProfileTransferDocumentSourceSlot(32, ProfileTransferDocumentRole.Current, 0),
            "config/tapal-saved-searches.json",
            schema,
            ProfileTransferDocumentSourceForm.AuthenticatedEnvelope,
            ProfileTransferDocumentEncoding.Utf8,
            utf8.Length,
            utf8,
            CancellationToken.None));
        var measured = ProfileTransferDocumentArchiveCodec.Measure(entry, CancellationToken.None);
        using var wire = new MemoryStream();
        await ProfileTransferDocumentArchiveCodec.WriteStreamingAsync(
            writerOwner,
            entry,
            (chunk, _) =>
            {
                wire.Write(chunk.Span);
                return Task.CompletedTask;
            },
            CancellationToken.None);
        Assert.Equal(measured, wire.Length);
        await using var readerOwner = new ProfileTransferDocumentProjection(_ => { }, _ => { }, _ => { });
        return ProfileTransferDocumentArchiveCodec.Decode(readerOwner, wire.ToArray(), CancellationToken.None);
    }

    private static MailSearchQuery ScopedQuery(string accountId, string expectedIncarnationId) =>
        new(
            Query: string.Empty,
            AccountIds: [accountId],
            FolderId: null,
            LabelId: null,
            After: null,
            Before: null,
            UnreadOnly: false,
            FlaggedOnly: false)
        {
            ExpectedAccountIncarnationId = expectedIncarnationId
        };

    private static SavedSearchService CreateEncryptedSavedSearchService(
        IPlatformServices platform,
        string documentPath,
        Action? onMigrated = null)
    {
        SavedSearchService? service = null;
        var storage = new EncryptedPrivateJsonStorage(
            platform,
            documentPath,
            SavedSearchService.EncryptionKeyName,
            SavedSearchService.EncryptionPurpose,
            new PassThroughMutationAdmission(),
            static options => new SavedSearchScopeTestJsonContext(new JsonSerializerOptions(options)).EncryptedPrivateJsonDocument);
        var documentStore = new PrivateJsonDocumentStore<SavedSearchDocument>(
            storage,
            SavedSearchJsonContext.SavedSearchDocument,
            SavedSearchService.ValidateRawDocument);
        service = new SavedSearchService(
            documentStore,
            (migrated, cancellationToken) =>
            {
                onMigrated?.Invoke();
                return service!.SaveAsync(migrated, cancellationToken);
            });
        return service;
    }

    private static async Task WriteEncryptedSavedSearchEnvelopeAsync(
        ISecretStore secretStore,
        string path,
        string plaintextJson)
    {
        var candidateKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var encodedKey = await secretStore.GetOrCreateAsync(
            SavedSearchService.EncryptionKeyName,
            candidateKey,
            CancellationToken.None);
        var key = Convert.FromBase64String(encodedKey);
        var plaintext = Encoding.UTF8.GetBytes(plaintextJson);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        var aad = Encoding.UTF8.GetBytes(SavedSearchService.EncryptionPurpose);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            var envelope = new EncryptedPrivateJsonDocument(
                1,
                "AES-256-GCM",
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
            await File.WriteAllBytesAsync(
                path,
                JsonSerializer.SerializeToUtf8Bytes(envelope, SavedSearchJsonContext.EncryptedPrivateJsonDocument));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static async Task ReplaceAccountIncarnationInDbAsync(
        string databasePath,
        string accountId,
        string folderId)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA foreign_keys = ON;
            DELETE FROM messages_fts WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);
            DELETE FROM message_labels WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);
            DELETE FROM messages WHERE account_id = $accountId;
            DELETE FROM threads WHERE account_id = $accountId;
            DELETE FROM labels WHERE account_id = $accountId;
            DELETE FROM folders WHERE id = $folderId OR account_id = $accountId;
            DELETE FROM accounts WHERE id = $accountId;
            """;
        cmd.Parameters.AddWithValue("$accountId", accountId);
        cmd.Parameters.AddWithValue("$folderId", folderId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static HttpResponseMessage GraphOkResponder(HttpRequestMessage request)
    {
        var pathAndQuery = request.RequestUri!.PathAndQuery;
        string body;
        if (pathAndQuery.Contains("me?$select=id,mail,userPrincipalName", StringComparison.Ordinal))
        {
            body = """{"id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","mail":"reader@outlook.com","userPrincipalName":"reader@outlook.com"}""";
        }
        else if (pathAndQuery.Contains("me?$select=id", StringComparison.Ordinal))
        {
            body = """{"id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""";
        }
        else if (pathAndQuery.Contains("organization?$select=id", StringComparison.Ordinal))
        {
            body = """{"value":[{"id":"11111111-2222-3333-4444-555555555555"}]}""";
        }
        else if (pathAndQuery.Contains("me/mailFolders?", StringComparison.Ordinal))
        {
            body = """{"value":[{"id":"inbox","displayName":"Inbox","wellKnownName":"inbox","totalItemCount":0,"unreadItemCount":0}]}""";
        }
        else
        {
            body = """{"value":[]}""";
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage GmailOkResponder(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        string body;
        if (string.Equals(uri.Host, "openidconnect.googleapis.com", StringComparison.OrdinalIgnoreCase))
        {
            body = """{"sub":"google-sub-reader"}""";
        }
        else if (uri.PathAndQuery.Contains("users/me/profile", StringComparison.Ordinal))
        {
            body = """{"emailAddress":"reader@gmail.com"}""";
        }
        else if (uri.PathAndQuery.Contains("users/me/labels", StringComparison.Ordinal))
        {
            body = """{"labels":[{"id":"INBOX","name":"INBOX","type":"system"}]}""";
        }
        else
        {
            body = """{"messages":[]}""";
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private static void DeleteDirectorySafe(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class PassThroughMutationAdmission : IPrivateDocumentMutationAdmission
    {
        public Task<T> RunAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken) =>
            actualProducer();

        public Task RunAsync(Func<Task> actualProducer, CancellationToken cancellationToken) =>
            actualProducer();
    }

    private sealed class TrackingSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> secrets = new(StringComparer.Ordinal);

        public int ReadCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public int GetOrCreateCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        public void ResetCounts()
        {
            ReadCalls = 0;
            SaveCalls = 0;
            GetOrCreateCalls = 0;
            DeleteCalls = 0;
        }

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
        {
            SaveCalls++;
            secrets[name] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
        {
            ReadCalls++;
            secrets.TryGetValue(name, out var value);
            return Task.FromResult(value);
        }

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
        {
            GetOrCreateCalls++;
            if (!secrets.TryGetValue(name, out var existing))
            {
                existing = candidate;
                secrets[name] = existing;
            }
            return Task.FromResult(existing);
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken)
        {
            DeleteCalls++;
            secrets.Remove(name);
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public int RequestCount => RequestedUris.Count;
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!);
            return Task.FromResult(responder(request));
        }
    }

    private sealed class TrackingGraphSelectedAccountAdmission(ProviderAccountWriter writer)
        : IGraphSelectedAccountAdmission, IQueueCreationIdentityIssuer
    {
        public int AcquireCalls { get; private set; }
        public int AdmitCalls { get; private set; }

        public Task<ProviderAccountWriterLease> AcquireSelectedGraphAccountOwnerAsync(
            string accountId,
            CancellationToken cancellationToken)
        {
            AcquireCalls++;
            return writer.AcquireAsync(accountId, cancellationToken);
        }

        public Task<IDisposable> AdmitAndRetainSelectedGraphAccountAsync(
            GraphAccountSettings settings,
            ProviderAccountWriterLease owner,
            CancellationToken cancellationToken)
        {
            AdmitCalls++;
            return Task.FromResult(owner.RetainOperation(writer, settings.AccountId));
        }

        public Task RequireExactSelectedGraphQueuePrincipalAsync(
            GraphAccountSettings settings,
            IQueueCreationIdentityAdmission admission,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<QueueCreationIdentity> CaptureCurrentAsync(
            string accountId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RequireSameCurrentAsync(
            QueueCreationIdentity expected,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TrackingImapAccountWriterAdmission(ProviderAccountWriter writer)
        : IImapAccountWriterAdmission
    {
        public int AdmitCalls { get; private set; }
        public ProviderAccountWriter Writer => writer;

        public Task AdmitAsync(
            ImapSmtpAccountSettings settings,
            ProviderAccountWriterLease owner,
            CancellationToken cancellationToken)
        {
            AdmitCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingImapGateway : IImapGateway
    {
        public int CallCount { get; private set; }
        public List<(RemoteMailFolder Folder, RemoteMessageSearchQuery Query)> SearchRequests { get; } = [];

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<IReadOnlyList<RemoteMailFolder>>(
                [new RemoteMailFolder("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 0, 0, true)]);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            RemoteMessageSearchQuery query,
            CancellationToken cancellationToken)
        {
            CallCount++;
            SearchRequests.Add((folder, query));
            return Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);
        }

        public Task<RemoteMessage?> FetchMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            string providerMessageId,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<RemoteMessage?>(null);
        }

        public Task SaveDraftAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest draft,
            string draftsFolderProviderPath,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.CompletedTask;
        }

        public Task<RemoteMessageMoveResult> MoveMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            string destinationFolderProviderPath,
            CancellationToken cancellationToken)
        {
            CallCount++;
            throw new NotSupportedException();
        }

        public Task DeleteMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool permanent,
            CancellationToken cancellationToken)
        {
            CallCount++;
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
            CallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingSmtpGateway : ISmtpGateway
    {
        public int CallCount { get; private set; }

        public Task<SendMailResult> SendAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new SendMailResult(true, "sent", DateTimeOffset.UtcNow));
        }
    }

    private sealed class TrackingPop3Gateway : IPop3Gateway
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            int limit,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<IReadOnlyList<RemoteMessage>>([]);
        }
    }

    private sealed class TrackingMailStore(SqliteLocalMailStore inner)
        : ILocalMailStore, IProviderAccountWriterStore, IFolderMetadataWriteStore
    {
        public int CallCount { get; private set; }
        public ProviderAccountWriter AccountWriter => inner.AccountWriter;

        public void ResetCounts() => CallCount = 0;

        private T Track<T>(T value)
        {
            CallCount++;
            return value;
        }

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            Track(inner.InitializeAsync(cancellationToken));

        public Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
            Track(inner.CheckHealthAsync(cancellationToken));

        public Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken) =>
            Track(inner.UpsertAccountAsync(account, cancellationToken));

        public Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(string accountId, CancellationToken cancellationToken) =>
            Track(inner.GetAccountLocalDataSummaryAsync(accountId, cancellationToken));

        public Task SetAccountEnabledAsync(string accountId, bool isEnabled, CancellationToken cancellationToken) =>
            Track(inner.SetAccountEnabledAsync(accountId, isEnabled, cancellationToken));

        public Task PrepareAccountLocalArchiveAsync(string accountId, CancellationToken cancellationToken) =>
            Track(inner.PrepareAccountLocalArchiveAsync(accountId, cancellationToken));

        public Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(string accountId, CancellationToken cancellationToken) =>
            Track(inner.DeleteAccountPersonalInformationAsync(accountId, cancellationToken));

        public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(string accountId, CancellationToken cancellationToken) =>
            Track(inner.DeleteAccountLocalDataAsync(accountId, cancellationToken));

        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken) =>
            Track(inner.ListAccountsAsync(cancellationToken));

        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken cancellationToken) =>
            Track(inner.ListFoldersAsync(accountId, cancellationToken));

        public Task UpsertFoldersAsync(IReadOnlyList<MailFolder> folders, CancellationToken cancellationToken) =>
            Track(inner.UpsertFoldersAsync(folders, cancellationToken));

        public Task UpsertFolderMetadataPreservingCountsAsync(IReadOnlyList<MailFolder> folders, CancellationToken cancellationToken) =>
            Track(((IFolderMetadataWriteStore)inner).UpsertFolderMetadataPreservingCountsAsync(folders, cancellationToken));

        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? accountId, CancellationToken cancellationToken) =>
            Track(inner.ListLabelsAsync(accountId, cancellationToken));

        public Task UpsertLabelsAsync(IReadOnlyList<MailLabel> labels, CancellationToken cancellationToken) =>
            Track(inner.UpsertLabelsAsync(labels, cancellationToken));

        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string messageId, CancellationToken cancellationToken) =>
            Track(inner.ListMessageLabelsAsync(messageId, cancellationToken));

        public Task UpsertMessageLabelsAsync(string messageId, IReadOnlyList<string> labelIds, CancellationToken cancellationToken) =>
            Track(inner.UpsertMessageLabelsAsync(messageId, labelIds, cancellationToken));

        public Task UpsertMessageSummariesAsync(IReadOnlyList<MailMessageSummary> messages, CancellationToken cancellationToken) =>
            Track(inner.UpsertMessageSummariesAsync(messages, cancellationToken));

        public Task UpsertMessageAsync(MailMessage message, string? rawMimeStorageKey, CancellationToken cancellationToken) =>
            Track(inner.UpsertMessageAsync(message, rawMimeStorageKey, cancellationToken));

        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken cancellationToken) =>
            Track(inner.ListUnifiedInboxAsync(page, cancellationToken));

        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string accountId, string folderId, PageRequest page, CancellationToken cancellationToken) =>
            Track(inner.ListMessagesAsync(accountId, folderId, page, cancellationToken));

        public Task<MailMessage?> ReadMessageAsync(string messageId, CancellationToken cancellationToken) =>
            Track(inner.ReadMessageAsync(messageId, cancellationToken));

        public Task<PageResult<MailMessageSummary>> SearchAsync(MailSearchQuery query, PageRequest page, CancellationToken cancellationToken) =>
            Track(inner.SearchAsync(query, page, cancellationToken));

        public Task SaveRawMimeAsync(string messageId, Stream rawMime, CancellationToken cancellationToken) =>
            Track(inner.SaveRawMimeAsync(messageId, rawMime, cancellationToken));

        public Task<string?> ReadRawMimeAsync(string messageId, CancellationToken cancellationToken) =>
            Track(inner.ReadRawMimeAsync(messageId, cancellationToken));

        public Task<AttachmentMetadata> SaveAttachmentAsync(string messageId, string fileName, string contentType, Stream content, CancellationToken cancellationToken) =>
            Track(inner.SaveAttachmentAsync(messageId, fileName, contentType, content, cancellationToken));

        public Task<byte[]?> ReadAttachmentAsync(string attachmentId, CancellationToken cancellationToken) =>
            Track(inner.ReadAttachmentAsync(attachmentId, cancellationToken));

        public Task<QueuedMailOperation> EnqueueOperationAsync(QueuedMailOperation operation, CancellationToken cancellationToken) =>
            Track(inner.EnqueueOperationAsync(operation, cancellationToken));

        public Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(int limit, CancellationToken cancellationToken) =>
            Track(inner.GetPendingOperationsAsync(limit, cancellationToken));

        public Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(string accountId, int limit, string leaseOwner, DateTimeOffset claimedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken) =>
            Track(inner.ClaimPendingOperationsAsync(accountId, limit, leaseOwner, claimedAt, leaseExpiresAt, cancellationToken));

        public Task<bool> RenewClaimedOperationLeaseAsync(string operationId, string leaseOwner, DateTimeOffset renewedAt, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken) =>
            Track(inner.RenewClaimedOperationLeaseAsync(operationId, leaseOwner, renewedAt, leaseExpiresAt, cancellationToken));

        public Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(int limit, CancellationToken cancellationToken) =>
            Track(inner.ListQueuedOperationsAsync(limit, cancellationToken));

        public Task<int> CountOperationConflictsAsync(string accountId, CancellationToken cancellationToken) =>
            Track(inner.CountOperationConflictsAsync(accountId, cancellationToken));

        public Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(IReadOnlyCollection<string> operationIds, CancellationToken cancellationToken) =>
            Track(inner.ReadQueuedOperationsAsync(operationIds, cancellationToken));

        public Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(string accountId, int limit, CancellationToken cancellationToken) =>
            Track(inner.ListReviewRequiredOperationsAsync(accountId, limit, cancellationToken));

        public Task MarkOperationCompletedAsync(string operationId, DateTimeOffset completedAt, CancellationToken cancellationToken) =>
            Track(inner.MarkOperationCompletedAsync(operationId, completedAt, cancellationToken));

        public Task<bool> MarkClaimedOperationCompletedAsync(string operationId, string leaseOwner, DateTimeOffset completedAt, CancellationToken cancellationToken) =>
            Track(inner.MarkClaimedOperationCompletedAsync(operationId, leaseOwner, completedAt, cancellationToken));

        public Task MarkOperationFailedAsync(QueuedMailOperation operation, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken) =>
            Track(inner.MarkOperationFailedAsync(operation, error, attemptedAt, cancellationToken));

        public Task<bool> MarkClaimedOperationFailedAsync(QueuedMailOperation operation, string leaseOwner, string error, DateTimeOffset attemptedAt, CancellationToken cancellationToken) =>
            Track(inner.MarkClaimedOperationFailedAsync(operation, leaseOwner, error, attemptedAt, cancellationToken));

        public Task<bool> MarkClaimedOperationRequiresReviewAsync(string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken) =>
            Track(inner.MarkClaimedOperationRequiresReviewAsync(operationId, leaseOwner, reason, detectedAt, cancellationToken));

        public Task<bool> MarkClaimedOperationConflictAsync(string operationId, string leaseOwner, string reason, DateTimeOffset detectedAt, CancellationToken cancellationToken) =>
            Track(inner.MarkClaimedOperationConflictAsync(operationId, leaseOwner, reason, detectedAt, cancellationToken));

        public Task<bool> MarkOperationReconciledAsync(string operationId, DateTimeOffset reconciledAt, CancellationToken cancellationToken) =>
            Track(inner.MarkOperationReconciledAsync(operationId, reconciledAt, cancellationToken));

        public Task<bool> RetryOperationAfterReviewAsync(string operationId, DateTimeOffset requestedAt, CancellationToken cancellationToken) =>
            Track(inner.RetryOperationAfterReviewAsync(operationId, requestedAt, cancellationToken));

        public Task<bool> CancelOperationAsync(string operationId, DateTimeOffset cancelledAt, CancellationToken cancellationToken) =>
            Track(inner.CancelOperationAsync(operationId, cancelledAt, cancellationToken));

        public Task SaveSyncCheckpointAsync(SyncCheckpoint checkpoint, CancellationToken cancellationToken) =>
            Track(inner.SaveSyncCheckpointAsync(checkpoint, cancellationToken));

        public Task<SyncCheckpoint?> ReadSyncCheckpointAsync(string accountId, string folderId, CancellationToken cancellationToken) =>
            Track(inner.ReadSyncCheckpointAsync(accountId, folderId, cancellationToken));

        public Task UpdateMessageStateAsync(string messageId, bool? isRead, bool? isFlagged, CancellationToken cancellationToken) =>
            Track(inner.UpdateMessageStateAsync(messageId, isRead, isFlagged, cancellationToken));

        public Task MoveMessageToFolderAsync(string messageId, string folderId, CancellationToken cancellationToken) =>
            Track(inner.MoveMessageToFolderAsync(messageId, folderId, cancellationToken));

        public Task UpsertContactsAsync(IReadOnlyList<Contact> contacts, CancellationToken cancellationToken) =>
            Track(inner.UpsertContactsAsync(contacts, cancellationToken));

        public Task DeleteContactsAsync(IReadOnlyList<string> contactIds, CancellationToken cancellationToken) =>
            Track(inner.DeleteContactsAsync(contactIds, cancellationToken));

        public Task<PageResult<Contact>> ListContactsAsync(ContactQuery query, PageRequest page, CancellationToken cancellationToken) =>
            Track(inner.ListContactsAsync(query, page, cancellationToken));

        public Task<ContactCard?> GetContactCardAsync(string emailAddress, CancellationToken cancellationToken) =>
            Track(inner.GetContactCardAsync(emailAddress, cancellationToken));

        public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEvent> events, CancellationToken cancellationToken) =>
            Track(inner.UpsertCalendarEventsAsync(events, cancellationToken));

        public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(CalendarEventQuery query, PageRequest page, CancellationToken cancellationToken) =>
            Track(inner.ListCalendarEventsAsync(query, page, cancellationToken));

        public Task DeleteCalendarEventAsync(string eventId, CancellationToken cancellationToken) =>
            Track(inner.DeleteCalendarEventAsync(eventId, cancellationToken));
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SavedSearchDocument))]
[JsonSerializable(typeof(EncryptedPrivateJsonDocument))]
internal sealed partial class SavedSearchScopeTestJsonContext : JsonSerializerContext;

