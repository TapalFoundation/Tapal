using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class ImportParityTests
{
    [Fact]
    public async Task Apple_mail_import_ownership_supports_confirmed_selective_rollback()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-rollback-").FullName;
        try
        {
            var mailbox = Path.Combine(root, "source", "Inbox.mbox", "Data", "1", "Messages");
            Directory.CreateDirectory(mailbox);
            await WriteEmlxAsync(
                Path.Combine(mailbox, "rollback.emlx"),
                """
                Message-ID: <rollback@example.com>
                From: Archive <archive@example.com>
                To: Reader <reader@example.com>
                Subject: Rollback-owned import
                Date: Fri, 22 May 2026 09:00:00 +0000

                Created only by this import run.
                """);
            using var fixture = StoreFixture.Create();
            var platform = new LocalDevelopmentPlatformServices(Path.Combine(root, "state"));
            var outcomeStore = new ImportRunOutcomeStore(platform);
            var handle = Assert.IsType<ImportRunHandle>(await outcomeStore.StartAsync(
                ImportRunKind.AppleMail,
                DateTimeOffset.UtcNow,
                CancellationToken.None));

            var result = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(
                    Path.Combine(root, "source"),
                    OwnershipRunFingerprint: handle.RunFingerprint),
                fixture.Store,
                CancellationToken.None);
            Assert.True(await outcomeStore.CompleteAsync(
                handle,
                ImportRunOutcome.Completed,
                result.ImportedMessages,
                result.DuplicateMessages,
                result.Errors.Count,
                DateTimeOffset.UtcNow,
                CancellationToken.None));

            var owned = Assert.Single(await fixture.Store.ListLocalImportOwnedItemsAsync(
                handle.RunFingerprint,
                CancellationToken.None));
            Assert.Equal(LocalImportOwnedItemKind.Message, owned.Kind);
            Assert.Equal(LocalImportOwnedItemState.Committed, owned.State);
            Assert.DoesNotContain("Rollback-owned import", owned.ContentFingerprint, StringComparison.Ordinal);

            var rollback = new LocalImportRollbackService(
                fixture.Store,
                new LocalIdentityStore(platform),
                new MailRuleService(platform),
                outcomeStore);
            var preview = Assert.IsType<LocalImportRollbackPreview>(
                await rollback.GetLatestPreviewAsync(CancellationToken.None));
            Assert.Equal(1, preview.MessageCount);
            Assert.Equal(1, preview.TotalCount);

            var rollbackResult = await rollback.RollbackAsync(handle.RunFingerprint, CancellationToken.None);
            Assert.Equal(1, rollbackResult.RemovedCount);
            Assert.Null(await fixture.Store.ReadMessageAsync(owned.LocalId, CancellationToken.None));
            Assert.Null(await rollback.GetLatestPreviewAsync(CancellationToken.None));
            var state = Assert.Single(await outcomeStore.ListAsync(CancellationToken.None));
            Assert.NotNull(state.RolledBackAtUtc);
            Assert.Equal(LocalImportOwnedItemState.RolledBack, Assert.Single(
                await fixture.Store.ListLocalImportOwnedItemsAsync(
                    handle.RunFingerprint,
                    CancellationToken.None)).State);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Import_rollback_preserves_locally_changed_owned_contact()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-preserve-").FullName;
        try
        {
            using var fixture = StoreFixture.Create();
            var platform = new LocalDevelopmentPlatformServices(Path.Combine(root, "state"));
            var outcomeStore = new ImportRunOutcomeStore(platform);
            var handle = Assert.IsType<ImportRunHandle>(await outcomeStore.StartAsync(
                ImportRunKind.VCard,
                DateTimeOffset.UtcNow,
                CancellationToken.None));
            var imported = new Contact(
                "local-vcard-owned",
                "Imported Contact",
                ["imported@example.com"],
                Notes: "Original import");
            var fingerprint = LocalImportFingerprint.ForContact(imported);
            await fixture.Store.RecordLocalImportOwnershipAsync(
                handle.RunFingerprint,
                LocalImportOwnedItemKind.Contact,
                imported.Id,
                fingerprint,
                LocalImportOwnedItemState.Planned,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            await fixture.Store.UpsertContactsAsync([imported], CancellationToken.None);
            await fixture.Store.RecordLocalImportOwnershipAsync(
                handle.RunFingerprint,
                LocalImportOwnedItemKind.Contact,
                imported.Id,
                fingerprint,
                LocalImportOwnedItemState.Committed,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.True(await outcomeStore.CompleteAsync(
                handle,
                ImportRunOutcome.Completed,
                1,
                0,
                0,
                DateTimeOffset.UtcNow,
                CancellationToken.None));

            await fixture.Store.UpsertContactsAsync(
                [imported with { Notes = "User changed this after import" }],
                CancellationToken.None);
            var rollback = new LocalImportRollbackService(
                fixture.Store,
                new LocalIdentityStore(platform),
                new MailRuleService(platform),
                outcomeStore);
            var result = await rollback.RollbackAsync(handle.RunFingerprint, CancellationToken.None);

            Assert.Equal(0, result.RemovedCount);
            Assert.Equal(1, result.PreservedChangedCount);
            var preserved = Assert.IsType<Contact>(
                await fixture.Store.ReadContactAsync(imported.Id, CancellationToken.None));
            Assert.Equal("User changed this after import", preserved.Notes);
            Assert.Equal(LocalImportOwnedItemState.Preserved, Assert.Single(
                await fixture.Store.ListLocalImportOwnedItemsAsync(
                    handle.RunFingerprint,
                    CancellationToken.None)).State);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Apple_mail_import_reads_emlx_messages_into_local_store()
    {
        var root = Directory.CreateTempSubdirectory("tapal-apple-import-").FullName;
        try
        {
            var mailbox = Path.Combine(root, "Inbox.mbox", "Data", "1", "Messages");
            Directory.CreateDirectory(mailbox);
            await WriteAppleRulesPlistAsync(Path.Combine(root, "MailData", "SyncedRules.plist"));
            await WriteAppleSignatureAsync(Path.Combine(root, "MailData", "Signatures", "board.mailsignature"));
            await WriteEmlxAsync(
                Path.Combine(mailbox, "123.emlx"),
                """
                Message-ID: <apple-1@example.com>
                From: Alice <alice@example.com>
                To: Reader <reader@example.com>
                Subject: Apple Mail Import
                Date: Fri, 22 May 2026 09:00:00 +0000

                Imported from Apple Mail.
                """);
            using var fixture = StoreFixture.Create();

            var result = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(root),
                fixture.Store,
                CancellationToken.None);
            var search = await fixture.Store.SearchAsync(
                new MailSearchQuery(
                    "Apple Mail",
                    [result.Account.Id],
                    null,
                    null,
                    null,
                    null,
                    false,
                    false),
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(1, result.ImportedMessages);
            Assert.Equal(0, result.DuplicateMessages);
            Assert.Equal(0, result.ConflictMessages);
            Assert.Equal(1, result.VerifiedMessages);
            Assert.Equal(1, result.ImportedRules);
            Assert.Equal(1, result.UnsupportedRules);
            Assert.Single(result.RuleFiles);
            Assert.Equal(1, result.ImportedSignatures);
            Assert.Single(result.SignatureFiles);
            var signature = Assert.Single(result.Signatures);
            Assert.Equal("Board Signature", signature.Name);
            Assert.Contains("Regards", signature.SignatureHtml, StringComparison.Ordinal);
            var rule = Assert.Single(result.Rules, item => item.IsSupported);
            Assert.Equal("Apple subject cleanup", rule.Name);
            Assert.Equal(AppleMailRuleMatchField.Subject, rule.MatchField);
            Assert.Equal("Invoice", rule.Pattern);
            Assert.Equal(AppleMailRuleActionKind.MarkRead, rule.ActionKind);
            Assert.Contains(result.Folders, folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox);
            Assert.Equal(1, search.Total);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Apple_mail_import_reports_duplicates_conflicts_and_verification()
    {
        var root = Directory.CreateTempSubdirectory("tapal-apple-review-").FullName;
        try
        {
            var mailbox = Path.Combine(root, "Inbox.mbox", "Data", "1", "Messages");
            Directory.CreateDirectory(mailbox);
            await WriteEmlxAsync(
                Path.Combine(mailbox, "123.emlx"),
                """
                Message-ID: <apple-review@example.com>
                From: Alice <alice@example.com>
                To: Reader <reader@example.com>
                Subject: Apple Review One
                Date: Fri, 22 May 2026 09:00:00 +0000

                Imported once.
                """);
            await WriteEmlxAsync(
                Path.Combine(mailbox, "124.emlx"),
                """
                Message-ID: <apple-review@example.com>
                From: Alice <alice@example.com>
                To: Reader <reader@example.com>
                Subject: Apple Review Conflict
                Date: Fri, 22 May 2026 09:00:00 +0000

                Same message id, different content.
                """);
            using var fixture = StoreFixture.Create();
            var service = new AppleMailImportService();

            var first = await service.ImportAsync(new AppleMailImportOptions(root), fixture.Store, CancellationToken.None);
            var second = await service.ImportAsync(new AppleMailImportOptions(root), fixture.Store, CancellationToken.None);
            var messages = await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                first.Folders.Single(folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox).Id,
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(1, first.ImportedMessages);
            Assert.Equal(0, first.DuplicateMessages);
            Assert.Equal(1, first.ConflictMessages);
            Assert.Equal(1, first.VerifiedMessages);
            Assert.Single(first.Errors);
            Assert.Equal(0, second.ImportedMessages);
            Assert.Equal(1, second.DuplicateMessages);
            Assert.Equal(1, second.ConflictMessages);
            Assert.Equal(0, second.VerifiedMessages);
            Assert.Equal(1, messages.Total);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Apple_mail_import_adopts_exact_legacy_alpha_id_without_duplicate_or_rollback_ownership()
    {
        var root = Directory.CreateTempSubdirectory("tapal-apple-legacy-id-").FullName;
        try
        {
            var mailbox = Path.Combine(root, "Inbox.mbox", "Data", "1", "Messages");
            Directory.CreateDirectory(mailbox);
            await WriteEmlxAsync(
                Path.Combine(mailbox, "legacy.emlx"),
                """
                Message-ID: <apple-legacy-alpha@example.com>
                From: Archive <archive@example.com>
                To: Reader <reader@example.com>
                Subject: Apple legacy alpha ID
                Date: Fri, 22 May 2026 09:00:00 +0000

                Preserve the pre-namespace row.
                """);
            using var fixture = StoreFixture.Create();
            var service = new AppleMailImportService();
            var first = await service.ImportAsync(
                new AppleMailImportOptions(root),
                fixture.Store,
                CancellationToken.None);
            var folder = first.Folders.Single(item => item.Kind == WellKnownFolder.Inbox);
            var canonical = Assert.Single((await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                folder.Id,
                new PageRequest(0, 10),
                CancellationToken.None)).Items);
            var stored = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync(
                canonical.Id,
                CancellationToken.None));
            var raw = Assert.IsType<string>(await fixture.Store.ReadRawMimeAsync(
                canonical.Id,
                CancellationToken.None));
            Assert.Equal(1, await fixture.Store.DeleteMessagesAsync([canonical.Id], CancellationToken.None));
            const string legacyId = "<apple-legacy-alpha@example.com>";
            await fixture.Store.UpsertMessageAsync(
                stored with { Summary = stored.Summary with { Id = legacyId } },
                string.Empty,
                CancellationToken.None);
            await fixture.Store.SaveRawMimeAsync(
                legacyId,
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw)),
                CancellationToken.None);

            var second = await service.ImportAsync(
                new AppleMailImportOptions(root, OwnershipRunFingerprint: "new-run-must-not-own-legacy"),
                fixture.Store,
                CancellationToken.None);
            var after = await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                folder.Id,
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(0, second.ImportedMessages);
            Assert.Equal(1, second.DuplicateMessages);
            Assert.Empty(second.Errors);
            Assert.Equal(legacyId, Assert.Single(after.Items).Id);
            Assert.Null(await fixture.Store.ReadMessageAsync(canonical.Id, CancellationToken.None));
            Assert.Empty(await fixture.Store.ListLocalImportOwnedItemsAsync(
                "new-run-must-not-own-legacy",
                CancellationToken.None));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Apple_mail_import_resumes_safely_after_cancellation_in_deterministic_order()
    {
        var root = Directory.CreateTempSubdirectory("tapal-apple-resume-").FullName;
        try
        {
            var mailbox = Path.Combine(root, "Inbox.mbox", "Data", "1", "Messages");
            Directory.CreateDirectory(mailbox);
            await WriteEmlxAsync(
                Path.Combine(mailbox, "002.emlx"),
                """
                Message-ID: <apple-resume-two@example.com>
                From: Two <two@example.com>
                To: Reader <reader@example.com>
                Subject: Resume Two
                Date: Fri, 22 May 2026 10:00:00 +0000

                Second deterministic item.
                """);
            await WriteEmlxAsync(
                Path.Combine(mailbox, "001.emlx"),
                """
                Message-ID: <apple-resume-one@example.com>
                From: One <one@example.com>
                To: Reader <reader@example.com>
                Subject: Resume One
                Date: Fri, 22 May 2026 09:00:00 +0000

                First deterministic item.
                """);
            using var fixture = StoreFixture.Create();
            var service = new AppleMailImportService();
            using var cancellation = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ImportAsync(
                new AppleMailImportOptions(root),
                fixture.Store,
                cancellation.Token,
                (progress, _) =>
                {
                    if (progress.ProcessedCount == 1)
                    {
                        cancellation.Cancel();
                    }

                    return ValueTask.CompletedTask;
                }));

            var resumed = await service.ImportAsync(
                new AppleMailImportOptions(root),
                fixture.Store,
                CancellationToken.None);
            var inbox = resumed.Folders.Single(folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox);
            var messages = await fixture.Store.ListMessagesAsync(
                resumed.Account.Id,
                inbox.Id,
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(1, resumed.ImportedMessages);
            Assert.Equal(1, resumed.DuplicateMessages);
            Assert.Equal(0, resumed.ConflictMessages);
            Assert.Equal(2, messages.Total);
            Assert.Contains(messages.Items, message => message.Subject == "Resume One");
            Assert.Contains(messages.Items, message => message.Subject == "Resume Two");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Apple_mail_import_namespaces_same_provider_message_id_by_import_account()
    {
        var firstRoot = Directory.CreateTempSubdirectory("tapal-apple-account-a-").FullName;
        var secondRoot = Directory.CreateTempSubdirectory("tapal-apple-account-b-").FullName;
        try
        {
            var firstMailbox = Path.Combine(firstRoot, "Inbox.mbox", "Messages");
            var secondMailbox = Path.Combine(secondRoot, "Inbox.mbox", "Messages");
            Directory.CreateDirectory(firstMailbox);
            Directory.CreateDirectory(secondMailbox);
            await WriteEmlxAsync(
                Path.Combine(firstMailbox, "001.emlx"),
                """
                Message-ID: <shared-import-id@example.com>
                From: First <first@example.com>
                To: Reader <reader@example.com>
                Subject: First account copy
                Date: Fri, 22 May 2026 09:00:00 +0000

                First account content.
                """);
            await WriteEmlxAsync(
                Path.Combine(secondMailbox, "001.emlx"),
                """
                Message-ID: <shared-import-id@example.com>
                From: Second <second@example.com>
                To: Reader <reader@example.com>
                Subject: Second account copy
                Date: Fri, 22 May 2026 10:00:00 +0000

                Second account content.
                """);
            using var fixture = StoreFixture.Create();
            var service = new AppleMailImportService();

            var first = await service.ImportAsync(new AppleMailImportOptions(firstRoot), fixture.Store, CancellationToken.None);
            var second = await service.ImportAsync(new AppleMailImportOptions(secondRoot), fixture.Store, CancellationToken.None);

            Assert.Equal(1, first.ImportedMessages);
            Assert.Equal(1, second.ImportedMessages);
            Assert.Equal(0, second.ConflictMessages);
            var firstMessage = Assert.Single((await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                first.Folders.Single(folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox).Id,
                new PageRequest(0, 10),
                CancellationToken.None)).Items);
            var secondMessage = Assert.Single((await fixture.Store.ListMessagesAsync(
                second.Account.Id,
                second.Folders.Single(folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox).Id,
                new PageRequest(0, 10),
                CancellationToken.None)).Items);
            Assert.NotEqual(firstMessage.Id, secondMessage.Id);
            Assert.Equal("shared-import-id@example.com", firstMessage.ProviderMessageId);
            Assert.Equal("shared-import-id@example.com", secondMessage.ProviderMessageId);
        }
        finally
        {
            TryDelete(firstRoot);
            TryDelete(secondRoot);
        }
    }

    [Fact]
    public async Task Apple_mail_import_reads_binary_synced_rules_plist_on_macos()
    {
        if (!CanUsePlutil())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("tapal-apple-binary-rules-").FullName;
        try
        {
            var rulePath = Path.Combine(root, "MailData", "SyncedRules.plist");
            await WriteAppleRulesPlistAsync(rulePath);
            await ConvertPlistAsync(rulePath, "binary1");
            using var fixture = StoreFixture.Create();

            var result = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(root),
                fixture.Store,
                CancellationToken.None);

            Assert.Equal(0, result.ImportedMessages);
            Assert.Equal(1, result.ImportedRules);
            Assert.Equal(1, result.UnsupportedRules);
            Assert.Single(result.RuleFiles);
            Assert.Empty(result.Errors);
            var rule = Assert.Single(result.Rules, item => item.IsSupported);
            Assert.Equal("Apple subject cleanup", rule.Name);
            Assert.Equal("Invoice", rule.Pattern);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Thunderbird_import_detects_profiles_and_reads_mbox_messages()
    {
        var home = Directory.CreateTempSubdirectory("tapal-thunderbird-home-").FullName;
        try
        {
            var thunderbirdRoot = Path.Combine(home, "Library", "Thunderbird");
            var profile = Path.Combine(thunderbirdRoot, "Profiles", "abc.default-release");
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await File.WriteAllTextAsync(
                Path.Combine(thunderbirdRoot, "profiles.ini"),
                """
                [Profile0]
                Name=default
                IsRelative=1
                Path=Profiles/abc.default-release
                Default=1
                """);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "Inbox"),
                """
                From sender@example.com Fri May 22 09:00:00 2026
                Message-ID: <tb-1@example.com>
                From: Sender <sender@example.com>
                To: Reader <reader@example.com>
                Subject: Thunderbird Import
                Date: Fri, 22 May 2026 09:00:00 +0000

                Imported from Thunderbird.
                """);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "msgFilterRules.dat"),
                """
                version="9"
                logging="no"
                name="Thunderbird sender cleanup"
                enabled="yes"
                type="17"
                action="Mark read"
                condition="AND (from,contains,sender@example.com)"
                name="Thunderbird unsupported multi-condition"
                enabled="yes"
                type="17"
                action="Delete"
                condition="AND (from,contains,sender@example.com) AND (subject,contains,Noise)"
                """);
            await File.WriteAllTextAsync(
                Path.Combine(profile, "abook.mab"),
                "DisplayName=Thunderbird Person;PrimaryEmail=tb-person@example.com;SecondEmail=tb-person+alt@example.com");
            using var fixture = StoreFixture.Create();

            var profiles = new ThunderbirdProfileDetector().Detect(home);
            var result = await new ThunderbirdImportService().ImportAsync(
                new ThunderbirdImportOptions(profile),
                fixture.Store,
                CancellationToken.None);
            var search = await fixture.Store.SearchAsync(
                new MailSearchQuery(
                    "Thunderbird",
                    [result.Account.Id],
                    null,
                    null,
                    null,
                    null,
                    false,
                    false),
                new PageRequest(0, 10),
                CancellationToken.None);
            var contacts = await fixture.Store.ListContactsAsync(
                new ContactQuery("Thunderbird Person", 10),
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Single(profiles);
            Assert.True(profiles[0].IsDefault);
            Assert.Single(profiles[0].AddressBookFiles);
            Assert.Equal(1, result.ImportedMessages);
            Assert.Equal(0, result.DuplicateMessages);
            Assert.Equal(0, result.ConflictMessages);
            Assert.Equal(1, result.VerifiedMessages);
            Assert.Equal(1, result.ImportedContacts);
            Assert.Single(result.AddressBookFiles);
            Assert.Equal(1, result.ImportedFilterRules);
            Assert.Equal(1, result.UnsupportedFilterRules);
            Assert.Single(result.FilterRuleFiles);
            var filterRule = Assert.Single(result.FilterRules, rule => rule.IsSupported);
            Assert.Equal("Thunderbird sender cleanup", filterRule.Name);
            Assert.Equal(ThunderbirdFilterRuleMatchField.From, filterRule.MatchField);
            Assert.Equal("sender@example.com", filterRule.Pattern);
            Assert.Equal(ThunderbirdFilterRuleActionKind.MarkRead, filterRule.ActionKind);
            Assert.Empty(result.Errors);
            var contact = Assert.Single(contacts.Items);
            Assert.Equal("Thunderbird Person", contact.DisplayName);
            Assert.Contains("tb-person@example.com", contact.EmailAddresses);
            Assert.Contains("tb-person+alt@example.com", contact.EmailAddresses);
            Assert.Equal(1, search.Total);
        }
        finally
        {
            TryDelete(home);
        }
    }

    [Fact]
    public async Task Thunderbird_import_reads_sqlite_address_book_contacts()
    {
        var home = Directory.CreateTempSubdirectory("tapal-thunderbird-contacts-").FullName;
        try
        {
            var profile = Path.Combine(home, "Library", "Thunderbird", "Profiles", "abc.default-release");
            Directory.CreateDirectory(profile);
            await WriteThunderbirdAddressBookSqliteAsync(Path.Combine(profile, "abook.sqlite"));
            using var fixture = StoreFixture.Create();

            var result = await new ThunderbirdImportService().ImportAsync(
                new ThunderbirdImportOptions(profile),
                fixture.Store,
                CancellationToken.None);
            var contacts = await fixture.Store.ListContactsAsync(
                new ContactQuery("sqlite-contact@example.com", 10),
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(0, result.ImportedMessages);
            Assert.Equal(1, result.ImportedContacts);
            Assert.Single(result.AddressBookFiles);
            Assert.Empty(result.Errors);
            var contact = Assert.Single(contacts.Items);
            Assert.Equal("SQLite Contact", contact.DisplayName);
            Assert.Equal("SQLite Org", contact.Organization);
            Assert.Equal("SQLite address book note", contact.Notes);
            Assert.Contains("sqlite-contact@example.com", contact.EmailAddresses);
            Assert.Contains("sqlite-alt@example.com", contact.EmailAddresses);
        }
        finally
        {
            TryDelete(home);
        }
    }

    [Fact]
    public async Task Thunderbird_import_reports_duplicates_on_rerun()
    {
        var home = Directory.CreateTempSubdirectory("tapal-thunderbird-review-").FullName;
        try
        {
            var thunderbirdRoot = Path.Combine(home, "Library", "Thunderbird");
            var profile = Path.Combine(thunderbirdRoot, "Profiles", "abc.default-release");
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "Inbox"),
                """
                From sender@example.com Fri May 22 09:00:00 2026
                Message-ID: <tb-review@example.com>
                From: Sender <sender@example.com>
                To: Reader <reader@example.com>
                Subject: Thunderbird Review
                Date: Fri, 22 May 2026 09:00:00 +0000

                Imported from Thunderbird once.
                """);
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();

            var first = await service.ImportAsync(new ThunderbirdImportOptions(profile), fixture.Store, CancellationToken.None);
            var second = await service.ImportAsync(new ThunderbirdImportOptions(profile), fixture.Store, CancellationToken.None);
            var messages = await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                first.Folders.Single(folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox).Id,
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(1, first.ImportedMessages);
            Assert.Equal(0, first.DuplicateMessages);
            Assert.Equal(0, first.ConflictMessages);
            Assert.Equal(1, first.VerifiedMessages);
            Assert.Equal(0, second.ImportedMessages);
            Assert.Equal(1, second.DuplicateMessages);
            Assert.Equal(0, second.ConflictMessages);
            Assert.Equal(0, second.VerifiedMessages);
            Assert.Empty(second.Errors);
            Assert.Equal(1, messages.Total);
        }
        finally
        {
            TryDelete(home);
        }
    }

    [Fact]
    public async Task Thunderbird_import_adopts_exact_legacy_alpha_id_without_duplicate_creation()
    {
        var profile = Directory.CreateTempSubdirectory("tapal-thunderbird-legacy-id-").FullName;
        try
        {
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "Inbox"),
                """
                From archive@example.com Fri May 22 09:00:00 2026
                Message-ID: <thunderbird-legacy-alpha@example.com>
                From: Archive <archive@example.com>
                To: Reader <reader@example.com>
                Subject: Thunderbird legacy alpha ID
                Date: Fri, 22 May 2026 09:00:00 +0000

                Preserve the pre-namespace Thunderbird row.
                """);
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();
            var first = await service.ImportAsync(
                new ThunderbirdImportOptions(profile),
                fixture.Store,
                CancellationToken.None);
            var folder = first.Folders.Single(item => item.Kind == WellKnownFolder.Inbox);
            var canonical = Assert.Single((await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                folder.Id,
                new PageRequest(0, 10),
                CancellationToken.None)).Items);
            var stored = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync(
                canonical.Id,
                CancellationToken.None));
            var raw = Assert.IsType<string>(await fixture.Store.ReadRawMimeAsync(
                canonical.Id,
                CancellationToken.None));
            Assert.Equal(1, await fixture.Store.DeleteMessagesAsync([canonical.Id], CancellationToken.None));
            const string legacyId = "<thunderbird-legacy-alpha@example.com>";
            await fixture.Store.UpsertMessageAsync(
                stored with { Summary = stored.Summary with { Id = legacyId } },
                string.Empty,
                CancellationToken.None);
            await fixture.Store.SaveRawMimeAsync(
                legacyId,
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw)),
                CancellationToken.None);

            var second = await service.ImportAsync(
                new ThunderbirdImportOptions(profile),
                fixture.Store,
                CancellationToken.None);
            var after = await fixture.Store.ListMessagesAsync(
                first.Account.Id,
                folder.Id,
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(0, second.ImportedMessages);
            Assert.Equal(1, second.DuplicateMessages);
            Assert.Empty(second.Errors);
            Assert.Equal(legacyId, Assert.Single(after.Items).Id);
            Assert.Null(await fixture.Store.ReadMessageAsync(canonical.Id, CancellationToken.None));
        }
        finally
        {
            TryDelete(profile);
        }
    }

    [Fact]
    public async Task Thunderbird_import_applies_max_messages_globally_and_resumes_deterministically()
    {
        var profile = Directory.CreateTempSubdirectory("tapal-thunderbird-limit-").FullName;
        try
        {
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "A-Inbox"),
                """
                From first@example.com Fri May 22 09:00:00 2026
                Message-ID: <tb-limit-1@example.com>
                From: First <first@example.com>
                To: Reader <reader@example.com>
                Subject: Limit One
                Date: Fri, 22 May 2026 09:00:00 +0000

                First item.
                From second@example.com Fri May 22 10:00:00 2026
                Message-ID: <tb-limit-2@example.com>
                From: Second <second@example.com>
                To: Reader <reader@example.com>
                Subject: Limit Two
                Date: Fri, 22 May 2026 10:00:00 +0000

                Second item.
                """);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "B-Inbox"),
                """
                From third@example.com Fri May 22 11:00:00 2026
                Message-ID: <tb-limit-3@example.com>
                From: Third <third@example.com>
                To: Reader <reader@example.com>
                Subject: Limit Three
                Date: Fri, 22 May 2026 11:00:00 +0000

                Third item.
                From fourth@example.com Fri May 22 12:00:00 2026
                Message-ID: <tb-limit-4@example.com>
                From: Fourth <fourth@example.com>
                To: Reader <reader@example.com>
                Subject: Limit Four
                Date: Fri, 22 May 2026 12:00:00 +0000

                Fourth item.
                """);
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();

            var limited = await service.ImportAsync(
                new ThunderbirdImportOptions(profile, MaxMessages: 2),
                fixture.Store,
                CancellationToken.None);
            var resumed = await service.ImportAsync(
                new ThunderbirdImportOptions(profile, MaxMessages: 4),
                fixture.Store,
                CancellationToken.None);

            Assert.Equal(2, limited.ImportedMessages);
            Assert.Equal(2, resumed.ImportedMessages);
            Assert.Equal(2, resumed.DuplicateMessages);
            Assert.Equal(0, resumed.ConflictMessages);
            Assert.Equal(4, resumed.Folders.Sum(folder => folder.TotalCount));
        }
        finally
        {
            TryDelete(profile);
        }
    }

    [Fact]
    public async Task Thunderbird_import_resumes_safely_after_streaming_cancellation()
    {
        var profile = Directory.CreateTempSubdirectory("tapal-thunderbird-resume-").FullName;
        try
        {
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await File.WriteAllTextAsync(
                Path.Combine(mailRoot, "Inbox"),
                """
                From first@example.com Fri May 22 09:00:00 2026
                Message-ID: <tb-resume-1@example.com>
                From: First <first@example.com>
                To: Reader <reader@example.com>
                Subject: Resume One
                Date: Fri, 22 May 2026 09:00:00 +0000

                First streamed item.
                From second@example.com Fri May 22 10:00:00 2026
                Message-ID: <tb-resume-2@example.com>
                From: Second <second@example.com>
                To: Reader <reader@example.com>
                Subject: Resume Two
                Date: Fri, 22 May 2026 10:00:00 +0000

                Second streamed item.
                """);
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();
            using var cancellation = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ImportAsync(
                new ThunderbirdImportOptions(profile),
                fixture.Store,
                cancellation.Token,
                (progress, _) =>
                {
                    if (progress.ProcessedCount == 1)
                    {
                        cancellation.Cancel();
                    }

                    return ValueTask.CompletedTask;
                }));

            var resumed = await service.ImportAsync(
                new ThunderbirdImportOptions(profile),
                fixture.Store,
                CancellationToken.None);

            Assert.Equal(1, resumed.ImportedMessages);
            Assert.Equal(1, resumed.DuplicateMessages);
            Assert.Equal(0, resumed.ConflictMessages);
            Assert.Equal(2, resumed.Folders.Sum(folder => folder.TotalCount));
        }
        finally
        {
            TryDelete(profile);
        }
    }

    private static async Task WriteEmlxAsync(string path, string rawMessage)
    {
        var bytes = Encoding.UTF8.GetBytes(rawMessage.Replace("\n", "\r\n", StringComparison.Ordinal));
        var prefix = Encoding.ASCII.GetBytes($"{bytes.Length}\n");
        await File.WriteAllBytesAsync(path, prefix.Concat(bytes).Concat(Encoding.UTF8.GetBytes("\n<?xml version=\"1.0\"?>")).ToArray());
    }

    private static async Task WriteAppleRulesPlistAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(
            path,
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <array>
              <dict>
                <key>RuleName</key><string>Apple subject cleanup</string>
                <key>RuleId</key><string>apple-rule-subject-cleanup</string>
                <key>Active</key><string>YES</string>
                <key>Criteria</key>
                <array>
                  <dict>
                    <key>Header</key><string>Subject</string>
                    <key>Qualifier</key><string>Contains</string>
                    <key>Expression</key><string>Invoice</string>
                  </dict>
                </array>
                <key>ShouldMarkAsRead</key><true/>
              </dict>
              <dict>
                <key>RuleName</key><string>Apple unsupported delete</string>
                <key>RuleId</key><string>apple-rule-unsupported-delete</string>
                <key>Active</key><string>YES</string>
                <key>Criteria</key>
                <array>
                  <dict>
                    <key>Header</key><string>From</string>
                    <key>Qualifier</key><string>Contains</string>
                    <key>Expression</key><string>noise@example.com</string>
                  </dict>
                  <dict>
                    <key>Header</key><string>Subject</string>
                    <key>Qualifier</key><string>Contains</string>
                    <key>Expression</key><string>Delete</string>
                  </dict>
                </array>
                <key>Actions</key>
                <array>
                  <dict>
                    <key>ActionType</key><string>Delete</string>
                  </dict>
                </array>
              </dict>
            </array>
            </plist>
            """);
    }

    private static bool CanUsePlutil() =>
        OperatingSystem.IsMacOS() && File.Exists("/usr/bin/plutil");

    private static async Task WriteAppleSignatureAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(
            path,
            """
            Content-Transfer-Encoding: 7bit
            Content-Type: text/html; charset=utf-8
            Message-Id: <board-signature@example.com>
            Mime-Version: 1.0

            <html><head><title>Board Signature</title></head><body><div>Regards,<br/>JP</div></body></html>
            """);
    }

    private static async Task ConvertPlistAsync(string path, string format)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("/usr/bin/plutil")
            {
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("-convert");
        process.StartInfo.ArgumentList.Add(format);
        process.StartInfo.ArgumentList.Add(path);
        Assert.True(process.Start(), "Could not start plutil.");
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var error = await errorTask;
        Assert.True(process.ExitCode == 0, error);
    }

    private static async Task WriteThunderbirdAddressBookSqliteAsync(string path)
    {
        SqliteRuntime.Initialize();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE properties(card TEXT NOT NULL, name TEXT NOT NULL, value TEXT NOT NULL);
            INSERT INTO properties(card, name, value) VALUES
                ('1', 'DisplayName', 'SQLite Contact'),
                ('1', 'PrimaryEmail', 'sqlite-contact@example.com'),
                ('1', 'SecondEmail', 'sqlite-alt@example.com'),
                ('1', 'Company', 'SQLite Org'),
                ('1', 'Notes', 'SQLite address book note');
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static void TryDelete(string root)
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

    private sealed class StoreFixture : IDisposable
    {
        private StoreFixture(string root, SqliteLocalMailStore store)
        {
            Root = root;
            Store = store;
        }

        public string Root { get; }

        public SqliteLocalMailStore Store { get; }

        public static StoreFixture Create()
        {
            var root = Directory.CreateTempSubdirectory("tapal-import-store-").FullName;
            return new StoreFixture(
                root,
                new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        Path.Combine(root, "tapal.db"),
                        Path.Combine(root, "blobs"),
                        EncryptAtRest: false,
                        EnableFullTextSearch: true),
                    new InMemorySecretStore()));
        }

        public void Dispose() => TryDelete(Root);
    }
}
