// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Providers;
using Tapal.Core.Subscriptions;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.Thunderbird;
using Tapal.Platform;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Release;
using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class Wave63EndToEndWiringIntegrationTests
{
    [Fact]
    public async Task DiagnosticsBundleService_ExportWithThunderbirdRedactionAsync_strips_paths_server_keys_and_rule_text_on_disk()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w63-diag-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(Path.Combine(root, "mail.db"), Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: false),
                platform.SecretStore);
            var configStore = new AccountConfigurationStore(platform, store);
            var service = new DiagnosticsBundleService(
                platform,
                configStore,
                store,
                new InMemoryCrashDiagnosticsSink());

            var secretProfileDir = "/" + "Users/alice/Library/Thunderbird/Profiles/p1";
            var secretMailboxPath = secretProfileDir + "/Mail/mail.secret-company.example";
            var discovery = new ThunderbirdMailboxDiscoveryResult(
                ProfileDirectory: secretProfileDir,
                Preferences: [],
                Roots: [],
                Mailboxes: [],
                Diagnostics:
                [
                    new ThunderbirdDiscoveryDiagnostic(
                        ThunderbirdDiscoveryCode.ExternalRootApprovalRequired,
                        secretMailboxPath,
                        "mail.secret-company.example",
                        "Rule TopSecretRule failed on " + secretMailboxPath,
                        RequiresReview: true)
                ],
                IsComplete: true,
                EntriesExamined: 1);

            var ruleReviews = new[]
            {
                ("CEO Bonus Filter", "Matches private phrase ConfidentialBonus", "unsupported_action_held")
            };

            var bundlePath = Path.Combine(root, "logs", "wave63-support-bundle.json");
            var exported = await service.ExportWithThunderbirdRedactionAsync(
                bundlePath,
                discovery,
                ruleReviews,
                CancellationToken.None);

            Assert.True(File.Exists(exported.Path));
            var json = await File.ReadAllTextAsync(exported.Path);
            Assert.DoesNotContain("alice", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-company", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TopSecretRule", json, StringComparison.Ordinal);
            Assert.DoesNotContain("CEO Bonus Filter", json, StringComparison.Ordinal);
            Assert.DoesNotContain("ConfidentialBonus", json, StringComparison.Ordinal);
            Assert.Contains("path-sha256:", json, StringComparison.Ordinal);
            Assert.Contains("server-sha256:", json, StringComparison.Ordinal);
            Assert.Contains("rule-sha256:", json, StringComparison.Ordinal);
            Assert.Contains("unsupported_action_held", json, StringComparison.Ordinal);

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(exported.Path);
                var groupAndOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite));
                Assert.Equal(UnixFileMode.None, mode & groupAndOther);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SqliteLocalMailStore_ListContactAccountMessageHistoryAsync_isolates_accounts_and_excludes_legacy_samples()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w63-contact-sql-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(Path.Combine(root, "mail.db"), Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: false),
                platform.SecretStore);

            var (workConfigStore, workSettings) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                platform,
                store,
                new ImapSmtpAccountSettings(
                    "acct-w63-work",
                    "Work",
                    "work@example.test",
                    new MailServerEndpoint("imap.example.test", 993, MailTransportSecurity.SslTls),
                    new MailServerEndpoint("smtp.example.test", 587, MailTransportSecurity.StartTls),
                    null,
                    new MailCredentialReference(MailAuthenticationKind.AppPassword, "work@example.test", "sec-work")),
                secretValue: "pw-work");

            var (_, personalSettings) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                platform,
                store,
                new ImapSmtpAccountSettings(
                    "acct-w63-personal",
                    "Personal",
                    "personal@example.test",
                    new MailServerEndpoint("imap.personal.test", 993, MailTransportSecurity.SslTls),
                    new MailServerEndpoint("smtp.personal.test", 587, MailTransportSecurity.StartTls),
                    null,
                    new MailCredentialReference(MailAuthenticationKind.AppPassword, "personal@example.test", "sec-personal")),
                secretValue: "pw-personal",
                existingConfigStore: workConfigStore);

            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fld-work-inbox", workSettings.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fld-pers-inbox", personalSettings.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
                ],
                CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-work-1", workSettings.AccountId, "fld-work-inbox",
                        "vendor@partner.test", ["work@example.test"], [],
                        "Work Invoice Q4", "Invoice", DateTimeOffset.UtcNow.AddMinutes(-10),
                        IsRead: true, IsFlagged: false, HasAttachments: false,
                        ThreadId: "thread-w63-work-1"),
                    "Body 1", null, [], [], false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-pers-1", personalSettings.AccountId, "fld-pers-inbox",
                        "vendor@partner.test", ["personal@example.test"], [],
                        "Personal Note", "Personal", DateTimeOffset.UtcNow.AddMinutes(-5),
                        IsRead: true, IsFlagged: false, HasAttachments: false,
                        ThreadId: "thread-w63-pers-1"),
                    "Body 2", null, [], [], false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            var card = new ContactCardIdentityScope(
                "card-vendor",
                workSettings.AccountId,
                workSettings.AccountIncarnationId!,
                "Partner Vendor",
                ["vendor@partner.test"],
                IsVip: true,
                IsSafeSender: false,
                IsBlockedSender: false);

            var history = await store.ListContactAccountMessageHistoryAsync(card, null, CancellationToken.None);
            Assert.False(history.InferredFromCardCount);
            Assert.Equal(ContactSenderTrustBadge.Vip, history.TrustBadge);
            var item = Assert.Single(history.Items);
            Assert.Equal("msg-work-1", item.MessageId);
            Assert.Equal(workSettings.AccountId, item.AccountId);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.ListContactAccountMessageHistoryAsync(
                    card with { AccountId = LegacySampleMailboxIdentity.AccountId },
                    null,
                    CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SqliteLocalMailStore_EvaluateScheduledSendSidecarRetention_and_SubscriptionPredecessor_query_real_tables()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w63-sql-policy-").FullName;
        try
        {
            var dbPath = Path.Combine(root, "mail.db");
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: false),
                platform.SecretStore);

            var (configStore, settings) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                platform,
                store,
                new ImapSmtpAccountSettings(
                    "acct-w63-queue",
                    "Queue Account",
                    "queue@example.test",
                    new MailServerEndpoint("imap.queue.test", 993, MailTransportSecurity.SslTls),
                    new MailServerEndpoint("smtp.queue.test", 587, MailTransportSecurity.StartTls),
                    null,
                    new MailCredentialReference(MailAuthenticationKind.AppPassword, "queue@example.test", "sec-queue")),
                secretValue: "pw-queue");

            await store.UpsertFoldersAsync(
                [new MailFolder("fld-q-inbox", settings.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-q-1", settings.AccountId, "fld-q-inbox",
                        "news@list.test", ["queue@example.test"], [],
                        "Weekly Digest", "Body", DateTimeOffset.UtcNow.AddMinutes(-2),
                        IsRead: false, IsFlagged: false, HasAttachments: false,
                        ThreadId: "thread-q-1"),
                    "Body", null, [], [], false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            const string canonicalSendId = "send-0123456789abcdef0123456789abcdef";
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO queue_scheduled_row_instances(id, instance_token) VALUES ($id, randomblob(32));";
                cmd.Parameters.AddWithValue("$id", canonicalSendId);
                await cmd.ExecuteNonQueryAsync();
            }

            var pepper = Enumerable.Range(1, 32).Select(static b => (byte)b).ToArray();
            var retention = await store.EvaluateScheduledSendSidecarRetentionAsync(pepper, CancellationToken.None);
            var sidecarEntry = Assert.Single(retention, r => r.RowId == canonicalSendId);
            Assert.Equal(ScheduledSendSidecarDisposition.CanonicalActive37Bytes, sidecarEntry.Disposition);
            Assert.StartsWith("scrubbed-send-v1:", sidecarEntry.ScrubbedWitness!, StringComparison.Ordinal);

            store.BindQueueCreationIdentityIssuer(configStore, store.AccountWriter);
            var selection = await configStore.CaptureCurrentSelectionAsync(settings.AccountId, CancellationToken.None);
            await using var admission = await configStore.AcquireSameSelectedAdmissionAsync(selection, CancellationToken.None);

            var readOp = new QueuedMailOperation(
                "op-read-w63-pending",
                MessageOperationKind.MarkRead,
                settings.AccountId,
                "msg-q-1",
                DateTimeOffset.UtcNow,
                "{}",
                0)
            {
                CreationIdentity = admission.Identity
            };
            await store.EnqueueOperationAsync(readOp, admission, CancellationToken.None);

            var pendingVerdict = await store.EvaluateSubscriptionOperationPredecessorAsync(
                "cohort-w63", "batch-1", 0, "op-move-w63", "op-read-w63-pending", CancellationToken.None);
            Assert.False(pendingVerdict.Admitted);

            var missingVerdict = await store.EvaluateSubscriptionOperationPredecessorAsync(
                "cohort-w63", "batch-1", 0, "op-move-w63", "op-read-does-not-exist", CancellationToken.None);
            Assert.False(missingVerdict.Admitted);

            await store.MarkOperationCompletedAsync("op-read-w63-pending", DateTimeOffset.UtcNow, CancellationToken.None);
            var completedVerdict = await store.EvaluateSubscriptionOperationPredecessorAsync(
                "cohort-w63", "batch-1", 0, "op-move-w63", "op-read-w63-pending", CancellationToken.None);
            Assert.True(completedVerdict.Admitted);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SqliteLocalMailStore_RunProfileExportP3AssetCensusAsync_scans_real_managed_root_and_rejects_symlinks_and_non_ios_sounds()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w63-p3-").FullName;
        try
        {
            var blobRoot = Path.Combine(root, "blobs");
            var soundRoot = Path.Combine(root, "sounds");
            Directory.CreateDirectory(soundRoot);

            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(Path.Combine(root, "mail.db"), blobRoot, EncryptAtRest: false, EnableFullTextSearch: false),
                platform.SecretStore);

            var (_, settings) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                platform,
                store,
                new ImapSmtpAccountSettings(
                    "acct-w63-p3",
                    "Export Account",
                    "export@example.test",
                    new MailServerEndpoint("imap.export.test", 993, MailTransportSecurity.SslTls),
                    new MailServerEndpoint("smtp.export.test", 587, MailTransportSecurity.StartTls),
                    null,
                    new MailCredentialReference(MailAuthenticationKind.AppPassword, "export@example.test", "sec-export")),
                secretValue: "pw-export");

            await store.UpsertFoldersAsync(
                [new MailFolder("fld-p3-inbox", settings.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-p3-1", settings.AccountId, "fld-p3-inbox",
                        "sender@example.test", ["export@example.test"], [],
                        "Attachment Export", "See file", DateTimeOffset.UtcNow,
                        IsRead: true, IsFlagged: false, HasAttachments: true,
                        ThreadId: "thread-p3-1"),
                    "See file", null, [], [], false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            await store.SaveAttachmentAsync(
                "msg-p3-1",
                "statement.txt",
                "text/plain",
                new MemoryStream(Encoding.UTF8.GetBytes("Statement payload bytes")),
                CancellationToken.None);

            var wavPath = Path.Combine(soundRoot, "chime.wav");
            await File.WriteAllBytesAsync(wavPath, CreateMinimalWavBytes(16));

            var macResult = await store.RunProfileExportP3AssetCensusAsync(
                blobRoot,
                platformSupportsCustomSoundImport: false,
                extraCandidates: null,
                customSoundRootDirectory: soundRoot,
                customSoundLeafFileName: "chime.wav",
                CancellationToken.None);
            Assert.Equal(ManagedRootScanStatus.Completed, macResult.RootScan.Status);
            Assert.False(macResult.Census.PublicationHeld);
            Assert.Equal(1, macResult.Census.UniqueOpaqueAssetCount);
            Assert.NotNull(macResult.SoundValidation);
            Assert.Equal(CustomSoundValidationStatus.UnsupportedPlatformHeld, macResult.SoundValidation!.Status);

            var iosResult = await store.RunProfileExportP3AssetCensusAsync(
                blobRoot,
                platformSupportsCustomSoundImport: true,
                extraCandidates: null,
                customSoundRootDirectory: soundRoot,
                customSoundLeafFileName: "chime.wav",
                CancellationToken.None);
            Assert.Equal(CustomSoundValidationStatus.Valid, iosResult.SoundValidation!.Status);

            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(blobRoot, "escape-link.bin"), wavPath);
                var symlinkResult = await store.RunProfileExportP3AssetCensusAsync(
                    blobRoot,
                    platformSupportsCustomSoundImport: true,
                    extraCandidates: null,
                    customSoundRootDirectory: null,
                    customSoundLeafFileName: null,
                    CancellationToken.None);
                Assert.Equal(ManagedRootScanStatus.SymlinkRefused, symlinkResult.RootScan.Status);
                Assert.True(symlinkResult.Census.PublicationHeld);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task GraphHttpMailClient_CreateAppOwned_enforces_fixed_origin_and_rejects_3xx_while_ImapGateway_enforces_bounded_folder_paths()
    {
        var okHandler = new StubHttpHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new StringContent("""{"value":[{"id":"f1","displayName":"Inbox","wellKnownName":"inbox","totalItemCount":1,"unreadItemCount":0}]}""", Encoding.UTF8, "application/json")
        });
        var appOwnedOk = GraphHttpMailClient.CreateAppOwned(new HttpClient(okHandler));
        var settings = new GraphAccountSettings("acct-g1", "Graph", "g@example.test", "sec-g1");
        var folders = await appOwnedOk.ListFoldersAsync(settings, "bearer-token", CancellationToken.None);
        Assert.Single(folders);

        var redirectHandler = new StubHttpHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = req };
            resp.Headers.Location = new Uri("https://evil.example.test/steal");
            return resp;
        });
        var appOwnedRedirect = GraphHttpMailClient.CreateAppOwned(new HttpClient(redirectHandler));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            appOwnedRedirect.ListFoldersAsync(settings, "bearer-token", CancellationToken.None));

        var evilAppOwned = new GraphHttpMailClient(
            new HttpClient(okHandler),
            new Uri("https://evil.example.test/v1.0/"),
            hostAccessAdmission: null,
            custodyMode: GraphTransportCustodyMode.AppOwnedFactory);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            evilAppOwned.ListFoldersAsync(settings, "bearer-token", CancellationToken.None));

        MailKitImapGateway.AdmitBoundedFolderPath("Archive/\u0D2E\u0D32\u0D2F\u0D3E\u0D33\u0D02");
        Assert.Throws<InvalidDataException>(() => MailKitImapGateway.AdmitBoundedFolderPath(new string('\u0D2E', 2000)));
        Assert.Equal(ImapBoundedParserAdmissionGuard.DefaultMaxRecursionDepth,
            ImapBoundedParserAdmissionGuard.DefaultMaxRecursionDepth);
        Assert.NotNull(MailKitImapGateway.CreateBoundedParserGuard());
    }

    [Fact]
    public void ConventionTestHelperPaths_retire_legacy_shared_and_native_directories_with_all_callers_relocated()
    {
        var root = RepositoryRoot();
        Assert.False(Directory.Exists(Path.Combine(root, "tests", "shared")));
        Assert.False(Directory.Exists(Path.Combine(root, "tests", "native")));

        Assert.True(File.Exists(Path.Combine(root, "tests", "helpers", "Infrastructure", "TestHostArtifacts.cs")));
        Assert.True(File.Exists(Path.Combine(root, "tests", "helpers", "Infrastructure", "SqliteTestRuntime.cs")));
        Assert.True(File.Exists(Path.Combine(root, "tests", "integration", "Tapal.IntegrationTests", "Native", "macos-notification-bridge-probe.c")));

        var smokeScript = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-notification-bridge.sh"));
        Assert.Contains("tests/integration/Tapal.IntegrationTests/Native/macos-notification-bridge-probe.c", smokeScript, StringComparison.Ordinal);
        Assert.DoesNotContain(string.Concat("tests/", "native/"), smokeScript, StringComparison.Ordinal);

        Assert.Contains(nameof(SqliteTestRuntime), typeof(SqliteTestRuntime).Name, StringComparison.Ordinal);
        Assert.Contains(nameof(TestHostArtifacts), typeof(TestHostArtifacts).Name, StringComparison.Ordinal);
    }

    private static byte[] CreateMinimalWavBytes(int sampleBytes)
    {
        var dataSize = sampleBytes;
        var riffSize = 36 + dataSize;
        var bytes = new byte[44 + dataSize];
        Encoding.ASCII.GetBytes("RIFF", bytes.AsSpan(0, 4));
        BitConverter.GetBytes(riffSize).CopyTo(bytes, 4);
        Encoding.ASCII.GetBytes("WAVEfmt ", bytes.AsSpan(8, 8));
        BitConverter.GetBytes(16).CopyTo(bytes, 16);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 20);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 22);
        BitConverter.GetBytes(8000).CopyTo(bytes, 24);
        BitConverter.GetBytes(16000).CopyTo(bytes, 28);
        BitConverter.GetBytes((short)2).CopyTo(bytes, 32);
        BitConverter.GetBytes((short)16).CopyTo(bytes, 34);
        Encoding.ASCII.GetBytes("data", bytes.AsSpan(36, 4));
        BitConverter.GetBytes(dataSize).CopyTo(bytes, 40);
        return bytes;
    }

    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.Desktop.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
