// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave46ListIdAndCategoryIngestionTests
{
    static Wave46ListIdAndCategoryIngestionTests()
    {
        SqliteRuntime.Initialize();
    }

    // L3332 (with L3337/L3339): Parser-proven List-ID metadata persists in 0086, projects through
    // ReadMailWindowAsync, refuses false inference from newsletter sender names or arbitrary MailLabels,
    // and clears stale 0086 evidence atomically on generic full-content rewrite (UpsertMessageAsync).
    [Fact]
    public async Task Local_import_persists_verified_list_id_refuses_label_inference_and_clears_on_rewrite_L3332()
    {
        var root = CreateWorkspaceScratchDir("w46-listid");
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w46-listid";
            const string folderId = "acct-w46-listid-inbox";
            await fixture.Store.UpsertAccountAsync(
                new MailAccount(accountId, "Imported Archive", "archive@local.tapal", MailProviderKind.Maildir, IsEnabled: false),
                CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync(
                [new MailFolder(folderId, accountId, "Inbox", WellKnownFolder.Inbox, null, 0, 0)],
                CancellationToken.None);
            await fixture.Store.UpsertLabelsAsync(
                [new MailLabel("lbl-promo", accountId, "CATEGORY_PROMOTIONS", "#B54028", "CATEGORY_PROMOTIONS")],
                CancellationToken.None);

            // 1. Positive RFC 2919 List-ID byte import -> persisted in 0086 and projected as VerifiedMimeListId.
            const string rawWithListId =
                "Message-ID: <w46-list-001@eng.example.org>\r\n" +
                "From: \"Engineering Updates\" <bot@eng.example.org>\r\n" +
                "To: reader@example.com\r\n" +
                "Subject: Weekly Architecture Digest\r\n" +
                "Date: Wed, 23 Dec 2026 09:00:00 +0000\r\n" +
                "List-ID: \"Engineering Updates\" <eng.list.example.org>\r\n" +
                "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nVerified list body.\r\n";

            using var docWithList = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(rawWithListId)),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None,
                includeCleaningEvidence: true);
            Assert.True(docWithList.HasCompleteProjection);
            var idWithList = await LocalMimeImportIdentity.CreateAsync(
                docWithList,
                accountId,
                LocalImportMessageIdFamily.Direct,
                LegacyMimeIdentityMode.BomAwareEml,
                CancellationToken.None);
            using var writeWithList = await OwnedMimeImportWrite.CreateAsync(
                docWithList,
                idWithList.CanonicalId,
                accountId,
                folderId,
                DateTimeOffset.UnixEpoch,
                idWithList.LegacyCandidateIds,
                runFingerprint: null,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            var res1 = await fixture.Store.ImportMessageBytesAsync(writeWithList.Request, CancellationToken.None);
            Assert.Equal(LocalImportMessageWriteDisposition.Created, res1.Disposition);

            // 2. Newsletter-like sender + arbitrary label matching CATEGORY_PROMOTIONS without MIME List-ID:
            //    must NOT infer List-ID or VerifiedProviderCategory.
            const string rawWithoutListId =
                "Message-ID: <w46-nolist-002@promo.example.org>\r\n" +
                "From: \"Weekly Digest Promotions\" <newsletter@promo.example.org>\r\n" +
                "To: reader@example.com\r\n" +
                "Subject: List-Id: Fake Subject Header\r\n" +
                "Date: Wed, 23 Dec 2026 09:05:00 +0000\r\n" +
                "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nUnproven newsletter body.\r\n";

            using var docWithoutList = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(rawWithoutListId)),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None,
                includeCleaningEvidence: true);
            Assert.True(docWithoutList.HasCompleteProjection);
            var idWithoutList = await LocalMimeImportIdentity.CreateAsync(
                docWithoutList,
                accountId,
                LocalImportMessageIdFamily.Direct,
                LegacyMimeIdentityMode.BomAwareEml,
                CancellationToken.None);
            using var writeWithoutList = await OwnedMimeImportWrite.CreateAsync(
                docWithoutList,
                idWithoutList.CanonicalId,
                accountId,
                folderId,
                DateTimeOffset.UnixEpoch,
                idWithoutList.LegacyCandidateIds,
                runFingerprint: null,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            var res2 = await fixture.Store.ImportMessageBytesAsync(writeWithoutList.Request, CancellationToken.None);
            Assert.Equal(LocalImportMessageWriteDisposition.Created, res2.Disposition);

            // Attach the label "CATEGORY_PROMOTIONS" to the unproven message; category evidence must remain Unknown.
            await fixture.Store.UpsertMessageLabelsAsync(
                idWithoutList.CanonicalId,
                ["lbl-promo"],
                CancellationToken.None);

            var listWindow = await ((IMailQueryWindowService)fixture.Store).ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new FolderMailQueryWindowScope(accountId, folderId)
                    {
                        InboxMode = InboxPresentationMode.Grouped,
                        GroupedDimension = InboxGroupingDimension.MailingList
                    },
                    TargetRawDepth: 25),
                CancellationToken.None);

            var verifiedRow = Assert.Single(listWindow.Items, x => x.Id == idWithList.CanonicalId);
            Assert.Equal(InboxClassificationSource.VerifiedMimeListId, verifiedRow.MailingListEvidence.Source);
            Assert.Equal("eng.list.example.org", verifiedRow.MailingListEvidence.ObservedListId);
            Assert.Equal(InboxClassificationSource.Unknown, verifiedRow.CategoryEvidence.Source);

            var unprovenRow = Assert.Single(listWindow.Items, x => x.Id == idWithoutList.CanonicalId);
            Assert.Equal(InboxClassificationSource.Unknown, unprovenRow.MailingListEvidence.Source);
            Assert.Null(unprovenRow.MailingListEvidence.ObservedListId);
            Assert.Equal(InboxClassificationSource.Unknown, unprovenRow.CategoryEvidence.Source);

            // 3. Generic full-content rewrite (UpsertMessageAsync) clears stale 0086 List-ID evidence atomically.
            var existingVerified = Assert.IsType<MailMessage>(
                await fixture.Store.ReadMessageAsync(idWithList.CanonicalId, CancellationToken.None));
            await fixture.Store.UpsertMessageAsync(
                new MailMessage(
                    existingVerified.Summary with { BodyPreview = "Rewritten generic content" },
                    "Rewritten generic content",
                    null,
                    [],
                    [],
                    false),
                null,
                CancellationToken.None);

            var windowAfterRewrite = await ((IMailQueryWindowService)fixture.Store).ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new FolderMailQueryWindowScope(accountId, folderId)
                    {
                        InboxMode = InboxPresentationMode.Grouped,
                        GroupedDimension = InboxGroupingDimension.MailingList
                    },
                    TargetRawDepth: 25),
                CancellationToken.None);
            var invalidatedRow = Assert.Single(windowAfterRewrite.Items, x => x.Id == idWithList.CanonicalId);
            Assert.Equal(InboxClassificationSource.Unknown, invalidatedRow.MailingListEvidence.Source);
            Assert.Null(invalidatedRow.MailingListEvidence.ObservedListId);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // L2163 Parity: AppleMailImportService and ThunderbirdImportService also emit IsEnabled=false accounts
    // so SqliteSelectedMessageReader verifies imported messages cleanly with LocalArchiveMessageSource.
    [Fact]
    public async Task Apple_and_thunderbird_imports_emit_disabled_archive_accounts_for_selected_reader_L2163()
    {
        var root = CreateWorkspaceScratchDir("w46-apple-tb-reader");
        try
        {
            using var fixture = StoreFixture.Create(Path.Combine(root, "store"));
            await fixture.Store.InitializeAsync(CancellationToken.None);

            // Apple Mail import service creates IsEnabled=false, AccountIncarnationId=null archive account cleanly.
            // Use an empty source root here because macOS sandbox EPERM on /Users blocks O_RDONLY walk by libtapal_source;
            // raw-byte ingestion below exercises SqliteSelectedMessageReader on the emitted Apple Mail account.
            var appleRoot = Path.Combine(root, "apple-mail");
            Directory.CreateDirectory(appleRoot);
            var appleResult = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(appleRoot),
                fixture.Store,
                CancellationToken.None);
            Assert.False(appleResult.Account.IsEnabled);
            Assert.Null(appleResult.Account.AccountIncarnationId);
            var persistedApple = Assert.Single(
                await fixture.Store.ListAccountsAsync(CancellationToken.None),
                a => string.Equals(a.Id, appleResult.Account.Id, StringComparison.Ordinal));
            Assert.False(persistedApple.IsEnabled);
            Assert.Null(persistedApple.AccountIncarnationId);

            var appleFolder = Assert.Single(await fixture.Store.ListFoldersAsync(appleResult.Account.Id, CancellationToken.None));
            const string appleMime =
                "Message-ID: <apple-w46@example.com>\r\n" +
                "From: Apple Sender <apple@example.com>\r\n" +
                "To: reader@example.com\r\n" +
                "Subject: Apple W46 List Archive\r\n" +
                "List-ID: <apple-team.list.example.org>\r\n" +
                "Date: Wed, 23 Dec 2026 09:10:00 +0000\r\n\r\nApple body content.\r\n";
            using (var docApple = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(appleMime)),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None,
                includeCleaningEvidence: true))
            {
                Assert.True(docApple.HasCompleteProjection);
                var idApple = await LocalMimeImportIdentity.CreateAsync(
                    docApple, appleResult.Account.Id, LocalImportMessageIdFamily.AppleMail,
                    LegacyMimeIdentityMode.AppleUtf8, CancellationToken.None);
                using var writeApple = await OwnedMimeImportWrite.CreateAsync(
                    docApple, idApple.CanonicalId, appleResult.Account.Id, appleFolder.Id,
                    DateTimeOffset.UnixEpoch, idApple.LegacyCandidateIds,
                    runFingerprint: null, DateTimeOffset.UtcNow, CancellationToken.None);
                var writeRes = await fixture.Store.ImportMessageBytesAsync(writeApple.Request, CancellationToken.None);
                Assert.Equal(LocalImportMessageWriteDisposition.Created, writeRes.Disposition);
            }

            var applePage = await fixture.Store.ListMessagesAsync(
                appleResult.Account.Id,
                appleFolder.Id,
                new PageRequest(0, 10),
                CancellationToken.None);
            var appleMsg = Assert.Single(applePage.Items);
            Assert.False(string.IsNullOrWhiteSpace(appleMsg.LocalIncarnationToken));
            var appleSnap = await fixture.Store.ReadSelectedMessageSnapshotAsync(
                appleResult.Account.Id,
                appleMsg.Id,
                appleMsg.LocalIncarnationToken!,
                64 * 1024,
                CancellationToken.None);
            Assert.NotNull(appleSnap);
            Assert.Equal(MailReaderRawStatus.Complete, appleSnap!.RawStatus);
            Assert.NotNull(appleSnap.LocalArchiveSource);

            // Thunderbird import service also creates IsEnabled=false, AccountIncarnationId=null archive account cleanly.
            var tbProfile = Path.Combine(root, "tb-profile");
            Directory.CreateDirectory(tbProfile);
            var tbResult = await new ThunderbirdImportService().ImportAsync(
                new ThunderbirdImportOptions(
                    tbProfile,
                    OwnershipRunFingerprint: "0123456789abcdef01234567")
                {
                    SourceRunStartedAtUtc = DateTimeOffset.UtcNow
                },
                fixture.Store,
                CancellationToken.None);
            Assert.False(tbResult.Account.IsEnabled);
            Assert.Null(tbResult.Account.AccountIncarnationId);
            var persistedTb = Assert.Single(
                await fixture.Store.ListAccountsAsync(CancellationToken.None),
                a => string.Equals(a.Id, tbResult.Account.Id, StringComparison.Ordinal));
            Assert.False(persistedTb.IsEnabled);
            Assert.Null(persistedTb.AccountIncarnationId);

            var tbFolder = (await fixture.Store.ListFoldersAsync(tbResult.Account.Id, CancellationToken.None)).FirstOrDefault();
            if (tbFolder is null)
            {
                tbFolder = new MailFolder($"{tbResult.Account.Id}-inbox", tbResult.Account.Id, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
                await fixture.Store.UpsertFoldersAsync([tbFolder], CancellationToken.None);
            }

            const string tbMime =
                "Message-ID: <tb-w46@example.com>\r\n" +
                "From: Thunderbird Sender <tb@example.com>\r\n" +
                "To: reader@example.com\r\n" +
                "Subject: Thunderbird W46 Archive\r\n" +
                "Date: Wed, 23 Dec 2026 09:20:00 +0000\r\n\r\nThunderbird body content.\r\n";
            using (var docTb = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(tbMime)),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None,
                includeCleaningEvidence: true))
            {
                Assert.True(docTb.HasCompleteProjection);
                var idTb = await LocalMimeImportIdentity.CreateAsync(
                    docTb, tbResult.Account.Id, LocalImportMessageIdFamily.Thunderbird,
                    LegacyMimeIdentityMode.None, CancellationToken.None);
                using var writeTb = await OwnedMimeImportWrite.CreateAsync(
                    docTb, idTb.CanonicalId, tbResult.Account.Id, tbFolder.Id,
                    DateTimeOffset.UnixEpoch, idTb.LegacyCandidateIds,
                    runFingerprint: null, DateTimeOffset.UtcNow, CancellationToken.None);
                var writeRes = await fixture.Store.ImportMessageBytesAsync(writeTb.Request, CancellationToken.None);
                Assert.Equal(LocalImportMessageWriteDisposition.Created, writeRes.Disposition);
            }

            var tbPage = await fixture.Store.ListMessagesAsync(
                tbResult.Account.Id,
                tbFolder.Id,
                new PageRequest(0, 10),
                CancellationToken.None);
            var tbMsg = Assert.Single(tbPage.Items);
            Assert.False(string.IsNullOrWhiteSpace(tbMsg.LocalIncarnationToken));
            var tbSnap = await fixture.Store.ReadSelectedMessageSnapshotAsync(
                tbResult.Account.Id,
                tbMsg.Id,
                tbMsg.LocalIncarnationToken!,
                64 * 1024,
                CancellationToken.None);
            Assert.NotNull(tbSnap);
            Assert.Equal(MailReaderRawStatus.Complete, tbSnap!.RawStatus);
            Assert.NotNull(tbSnap.LocalArchiveSource);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private sealed class StoreFixture : IDisposable
    {
        private StoreFixture(string root, string databasePath, SqliteLocalMailStore store)
        {
            Root = root;
            DatabasePath = databasePath;
            Store = store;
        }

        public string Root { get; }
        public string DatabasePath { get; }
        public SqliteLocalMailStore Store { get; }

        public static StoreFixture Create(string root)
        {
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "tapal.db");
            return new StoreFixture(
                root,
                dbPath,
                new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        dbPath,
                        Path.Combine(root, "blobs"),
                        EncryptAtRest: false,
                        EnableFullTextSearch: true),
                    new InMemorySecretStore()));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            TryDelete(Root);
        }
    }

    private static string CreateWorkspaceScratchDir(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w46-scratch", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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
