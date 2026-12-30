// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave51ThunderbirdProvenanceP3Tests
{
    static Wave51ThunderbirdProvenanceP3Tests()
    {
        Tapal.Data.Store.Sqlite.SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task L1686_thunderbird_rule_ownership_and_retention_preview_verify_exact_custody_without_granting_deletion()
    {
        var root = CreateScratchDirectory("w51-tb-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new Tapal.Data.Store.Sqlite.SqliteLocalMailStore(new TapalStoreOptions(
                Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                Path.Combine(platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-tb-w51";
            var inboxFolder = new MailFolder("tb-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Thunderbird Import", "tb@example.test", MailProviderKind.ThunderbirdImport, IsEnabled: false),
                CancellationToken.None);
            await store.UpsertFoldersAsync([inboxFolder], CancellationToken.None);

            var runFp = Guid.NewGuid().ToString("N")[..24];
            var now = DateTimeOffset.UtcNow;
            var policy = new LocalImportSourcePolicy(1, 3, 1_048_576, 32, 256, 1_048_576, 2_097_152, 65_536, 1_048_576, 1024, 1024);
            await store.RegisterLocalImportSourceRunAsync(
                new LocalImportSourceRun(runFp, LocalImportSourceRunKind.Thunderbird, accountId, policy, now),
                CancellationToken.None);
            await store.ActivateThunderbirdImportRunAsync(accountId, runFp, [inboxFolder], CancellationToken.None);

            var ruleId = $"thunderbird-rule-{runFp}-{Guid.NewGuid().ToString("N")[..16]}";
            var creationToken = Guid.NewGuid().ToString("N");
            var rule = new MailRuleDefinition(
                Id: ruleId,
                Name: "Move Invoices",
                Order: 1,
                IsEnabled: true,
                MatchField: MailRuleMatchField.Subject,
                Pattern: "Invoice",
                ActionKind: MailRuleActionKind.MarkRead,
                TargetId: null,
                TargetName: null,
                TargetProviderPath: null,
                TargetAccountId: null,
                StopProcessing: false)
            {
                MatchAccountId = accountId,
                MatchFolderIds = [inboxFolder.Id],
                ThunderbirdImportRunFingerprint = runFp,
                ThunderbirdImportCreationToken = creationToken,
                ThunderbirdImportCustody = true
            };
            var ruleFp = MailRuleService.FingerprintForImport(rule);

            await store.RecordThunderbirdRuleOwnershipAsync(
                runFp, rule.Id, accountId, creationToken, ruleFp, LocalImportOwnedItemState.Planned, now, CancellationToken.None);

            var ruleService = new MailRuleService(platform);
            var snapshot = await ruleService.ReadMutationSnapshotAsync(CancellationToken.None);
            Assert.True(await ruleService.TryAppendThunderbirdImportRulesAsync(snapshot, [rule], [rule.Id], CancellationToken.None));

            await store.RecordThunderbirdRuleOwnershipAsync(
                runFp, rule.Id, accountId, creationToken, ruleFp, LocalImportOwnedItemState.Committed, DateTimeOffset.UtcNow, CancellationToken.None);

            var previewService = new ThunderbirdRuleRetentionPreviewService(ruleService, store);
            var page = await previewService.PreviewAsync(accountId, runFp, 0, 50, CancellationToken.None);

            Assert.False(page.GrantsDeletionAuthority);
            Assert.True(page.ExactSourceRunAndAccount);
            Assert.Equal(ThunderbirdRulePointerObservation.SameActive, page.Pointer);
            var entry = Assert.Single(page.Entries);
            Assert.Equal(rule.Id, entry.RuleId);
            Assert.Equal(ThunderbirdRuleRetentionHoldReason.CurrentSourceRun, entry.WithheldReason);
            Assert.True(entry.HasExactFutureCreationEvidence);
            Assert.Equal(1, page.ExactFutureCreationEvidenceCount);

            // Editing rule pattern mismatches the committed creation fingerprint -> EditedOrRecreated hold.
            var editedSnapshot = await ruleService.ReadMutationSnapshotAsync(CancellationToken.None);
            var editedRule = rule with { Pattern = "Edited Invoice Pattern" };
            Assert.True(await ruleService.TrySaveUserMutationAsync(editedSnapshot, [editedRule], [editedRule.Id], CancellationToken.None));

            var editedPage = await previewService.PreviewAsync(accountId, runFp, 0, 50, CancellationToken.None);
            Assert.False(editedPage.GrantsDeletionAuthority);
            var editedEntry = Assert.Single(editedPage.Entries);
            Assert.Equal(ThunderbirdRuleRetentionHoldReason.EditedOrRecreated, editedEntry.WithheldReason);
            Assert.False(editedEntry.HasExactFutureCreationEvidence);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L1686_L1874_source_run_contacts_cannot_masquerade_as_local_vcard_witnesses()
    {
        var root = CreateScratchDirectory("w51-tb-iso-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var store = new Tapal.Data.Store.Sqlite.SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-tb-iso";
            var inbox = new MailFolder("tb-iso-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Thunderbird Iso", "tb-iso@example.test", MailProviderKind.ThunderbirdImport, IsEnabled: false),
                CancellationToken.None);
            await store.UpsertFoldersAsync([inbox], CancellationToken.None);

            var runFp = Guid.NewGuid().ToString("N")[..24];
            var now = DateTimeOffset.UtcNow;
            var policy = new LocalImportSourcePolicy(1, 3, 1_048_576, 32, 256, 1_048_576, 2_097_152, 65_536, 1_048_576, 1024, 1024);
            await store.RegisterLocalImportSourceRunAsync(
                new LocalImportSourceRun(runFp, LocalImportSourceRunKind.Thunderbird, accountId, policy, now),
                CancellationToken.None);

            var contact = new Contact("contact-tb-iso-1", "Thunderbird Contact", ["tbc@example.test"], IsFavorite: false, SourceAccountId: null);
            var fp = LocalImportFingerprint.ForContact(contact);
            await store.RecordLocalImportOwnershipAsync(
                runFp, LocalImportOwnedItemKind.Contact, contact.Id, fp, LocalImportOwnedItemState.Planned, now, CancellationToken.None);
            Assert.True(await store.InsertOwnedImportContactAsync(runFp, contact, fp, now, CancellationToken.None));

            await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "SELECT COUNT(*) FROM local_import_vcard_origin_witnesses WHERE run_fingerprint = $run;";
                checkCmd.Parameters.AddWithValue("$run", runFp);
                Assert.Equal(0L, Convert.ToInt64(await checkCmd.ExecuteScalarAsync()));

                await using var spoofCmd = conn.CreateCommand();
                spoofCmd.CommandText = """
                    INSERT INTO local_import_vcard_origin_witnesses (
                        run_fingerprint, item_kind, local_id, content_fingerprint, contact_creation_token, recorded_at_utc)
                    VALUES ($run, 'Contact', $id, $fp, NULL, $at);
                    """;
                spoofCmd.Parameters.AddWithValue("$run", runFp);
                spoofCmd.Parameters.AddWithValue("$id", contact.Id);
                spoofCmd.Parameters.AddWithValue("$fp", fp);
                spoofCmd.Parameters.AddWithValue("$at", now.ToString("O"));
                await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => spoofCmd.ExecuteNonQueryAsync());
            }

            await using var writer = store.AccountWriter.TryAcquire("acct-restored-tb-check")!;
            Assert.NotNull(writer);
            var denied = await ((IRestoredAccountReservationStore)store).ReserveRestoredAccountAsync(
                writer,
                new RestoredAccountReservationRequest(
                    Guid.NewGuid().ToString("N"),
                    Guid.NewGuid().ToString("N"),
                    new MailAccount("acct-restored-tb-check", "Blocked", "blocked-tb@example.test", MailProviderKind.ImapSmtp, IsEnabled: false)),
                CancellationToken.None);
            Assert.Equal(RestoredAccountReservationOutcome.NotEligible, denied.Outcome);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    private static string CreateScratchDirectory(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w51-scratch", $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
