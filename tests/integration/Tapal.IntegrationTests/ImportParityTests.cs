using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.Gmail;

namespace Tapal.IntegrationTests;

public sealed class ImportParityTests
{
    [Fact]
    public async Task Apple_mail_import_ownership_supports_confirmed_selective_rollback()
    {
        var root = CreateCanonicalTempDirectory("tapal-import-rollback-");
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
            Assert.Equal(1, (await fixture.Store.ListFoldersAsync(
                result.Account.Id,
                CancellationToken.None)).Sum(folder => folder.TotalCount));

            var rollbackResult = await rollback.RollbackAsync(handle.RunFingerprint, CancellationToken.None);
            Assert.Equal(1, rollbackResult.RemovedCount);
            Assert.Null(await fixture.Store.ReadMessageAsync(owned.LocalId, CancellationToken.None));
            Assert.Equal(0, (await fixture.Store.ListFoldersAsync(
                result.Account.Id,
                CancellationToken.None)).Sum(folder => folder.TotalCount));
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
        var root = CreateCanonicalTempDirectory("tapal-import-preserve-");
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
            Assert.True(await fixture.Store.InsertOwnedImportContactAsync(
                handle.RunFingerprint,
                imported,
                fingerprint,
                DateTimeOffset.UtcNow,
                CancellationToken.None));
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
        var root = CreateCanonicalTempDirectory("tapal-apple-import-");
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
        var root = CreateCanonicalTempDirectory("tapal-apple-review-");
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
        var root = CreateCanonicalTempDirectory("tapal-apple-legacy-id-");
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

            const string secondRunFingerprint = "0123456789abcdef01234567";
            var second = await service.ImportAsync(
                new AppleMailImportOptions(root, OwnershipRunFingerprint: secondRunFingerprint),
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
                secondRunFingerprint,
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
        var root = CreateCanonicalTempDirectory("tapal-apple-resume-");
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
        var firstRoot = CreateCanonicalTempDirectory("tapal-apple-account-a-");
        var secondRoot = CreateCanonicalTempDirectory("tapal-apple-account-b-");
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

        var root = CreateCanonicalTempDirectory("tapal-apple-binary-rules-");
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
        var home = CreateCanonicalTempDirectory("tapal-thunderbird-home-");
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
            await WriteThunderbirdPrefsAsync(profile);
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
                """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");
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
                CreateThunderbirdOptions(profile),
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
            Assert.Equal(["Some Thunderbird filter rules need manual translation."], result.Errors);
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
        var home = CreateCanonicalTempDirectory("tapal-thunderbird-contacts-");
        try
        {
            var profile = Path.Combine(home, "Library", "Thunderbird", "Profiles", "abc.default-release");
            Directory.CreateDirectory(Path.Combine(profile, "Mail", "example.test"));
            await WriteThunderbirdPrefsAsync(profile);
            await WriteThunderbirdAddressBookSqliteAsync(Path.Combine(profile, "abook.sqlite"));
            using var fixture = StoreFixture.Create();

            var result = await new ThunderbirdImportService().ImportAsync(
                CreateThunderbirdOptions(profile),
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
        var home = CreateCanonicalTempDirectory("tapal-thunderbird-review-");
        try
        {
            var thunderbirdRoot = Path.Combine(home, "Library", "Thunderbird");
            var profile = Path.Combine(thunderbirdRoot, "Profiles", "abc.default-release");
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await WriteThunderbirdPrefsAsync(profile);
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
                """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();

            var first = await service.ImportAsync(CreateThunderbirdOptions(profile), fixture.Store, CancellationToken.None);
            var second = await service.ImportAsync(CreateThunderbirdOptions(profile), fixture.Store, CancellationToken.None);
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
        var profile = CreateCanonicalTempDirectory("tapal-thunderbird-legacy-id-");
        try
        {
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await WriteThunderbirdPrefsAsync(profile);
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
                """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();
            var first = await service.ImportAsync(
                CreateThunderbirdOptions(profile),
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
                CreateThunderbirdOptions(profile),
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
        var profile = CreateCanonicalTempDirectory("tapal-thunderbird-limit-");
        try
        {
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await WriteThunderbirdPrefsAsync(profile);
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
                """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");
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
                """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();

            var limited = await service.ImportAsync(
                CreateThunderbirdOptions(profile, maxMessages: 2),
                fixture.Store,
                CancellationToken.None);
            var resumed = await service.ImportAsync(
                CreateThunderbirdOptions(profile, maxMessages: 4),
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
        var profile = CreateCanonicalTempDirectory("tapal-thunderbird-resume-");
        try
        {
            var mailRoot = Path.Combine(profile, "Mail", "example.test");
            Directory.CreateDirectory(mailRoot);
            await WriteThunderbirdPrefsAsync(profile);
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
                """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");
            using var fixture = StoreFixture.Create();
            var service = new ThunderbirdImportService();
            using var cancellation = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ImportAsync(
                CreateThunderbirdOptions(profile),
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
                CreateThunderbirdOptions(profile),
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

    // L1452: same-client Gmail MIME emission -> SimpleMimeParser + direct EML ByteMimeParser -> SQLite roundtrip.
    [Fact]
    public async Task Same_client_gmail_mime_rfc2231_long_unicode_attachment_roundtrips_through_direct_eml_import()
    {
        const string longUnicodeFileName =
            "€-résumé-🚀-project-specs-2026-日本語ドキュメント-final-signed-attachment-copy.pdf";
        string? capturedRawMime = null;
        var handler = new GmailRawCaptureHandler(rawMime => capturedRawMime = rawMime);
        var gmailClient = new GmailHttpApiClient(new HttpClient(handler));
        var settings = new GmailAccountSettings(
            "acct-gmail-rfc2231",
            "Gmail",
            "sender@gmail.com",
            "secret");
        var draft = new GmailDraftRequest(
            From: "Sender <sender@gmail.com>",
            To: ["Recipient <recipient@example.com>"],
            Cc: [],
            Bcc: [],
            Subject: "RFC 2231 long attachment",
            PlainTextBody: "Body text.",
            HtmlBody: null,
            Attachments:
            [
                new GmailAttachment("att-1", longUnicodeFileName, "application/pdf", "%PDF-1.4\n"u8.ToArray())
            ],
            ClientOperationId: "gmail-rfc2231-op-1");

        var sendResult = await gmailClient.SendAsync(settings, "token", draft, CancellationToken.None);
        Assert.True(sendResult.Sent);
        Assert.NotNull(capturedRawMime);
        Assert.Contains("filename*=utf-8''", capturedRawMime!, StringComparison.OrdinalIgnoreCase);

        var simpleParsed = SimpleMimeParser.Parse(capturedRawMime!, "fallback");
        var simpleAttachment = Assert.Single(simpleParsed.Attachments);
        Assert.Equal(longUnicodeFileName, simpleAttachment.FileName);

        using var fixture = StoreFixture.Create();
        await fixture.Store.InitializeAsync(CancellationToken.None);
        await fixture.Store.UpsertAccountAsync(
            new MailAccount("acct-direct-eml", "Direct EML", "direct@example.com", MailProviderKind.Maildir, false),
            CancellationToken.None);
        await fixture.Store.UpsertFoldersAsync(
            [new MailFolder("acct-direct-eml-inbox", "acct-direct-eml", "Inbox", WellKnownFolder.Inbox, null, 0, 0)],
            CancellationToken.None);

        var rawBytes = Encoding.UTF8.GetBytes(capturedRawMime!);
        using var document = await BoundedMimeInput.ReadEmlAsync(
            new MemoryStream(rawBytes),
            MimeImportLimits.LocalFileDefault,
            CancellationToken.None);
        Assert.True(document.HasCompleteProjection);
        var identity = await LocalMimeImportIdentity.CreateAsync(
            document,
            "acct-direct-eml",
            LocalImportMessageIdFamily.Direct,
            LegacyMimeIdentityMode.BomAwareEml,
            CancellationToken.None);
        using var write = await OwnedMimeImportWrite.CreateAsync(
            document,
            identity.CanonicalId,
            "acct-direct-eml",
            "acct-direct-eml-inbox",
            DateTimeOffset.UnixEpoch,
            identity.LegacyCandidateIds,
            runFingerprint: null,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var importResult = await fixture.Store.ImportMessageBytesAsync(write.Request, CancellationToken.None);
        Assert.Equal(LocalImportMessageWriteDisposition.Created, importResult.Disposition);

        var stored = await fixture.Store.ReadMessageAsync(identity.CanonicalId, CancellationToken.None);
        Assert.NotNull(stored);
        var storedAttachment = Assert.Single(stored!.Attachments);
        Assert.Equal(longUnicodeFileName, storedAttachment.FileName);
    }

    // L1452: external RFC 2231 continuations across direct EML, Apple Mail, and Thunderbird, plus
    // Incomplete projection holds when Content-Disposition / multipart framing is malformed.
    [Fact]
    public async Task External_rfc2231_filenames_import_across_eml_apple_mail_and_thunderbird_with_incomplete_recovery()
    {
        var root = CreateCanonicalTempDirectory("tapal-rfc2231-import-");
        try
        {
            const string mixedRfc2231Raw =
                "Message-ID: <external-rfc2231-valid@example.com>\r\n" +
                "From: External <ext@example.com>\r\n" +
                "To: Reader <reader@example.com>\r\n" +
                "Subject: External RFC 2231\r\n" +
                "Date: Fri, 22 May 2026 09:00:00 +0000\r\n" +
                "MIME-Version: 1.0\r\n" +
                "Content-Type: multipart/mixed; boundary=extbound\r\n\r\n" +
                "--extbound\r\n" +
                "Content-Type: text/plain; charset=utf-8\r\n\r\n" +
                "External body.\r\n" +
                "--extbound\r\n" +
                "Content-Type: application/octet-stream\r\n" +
                "Content-Disposition: attachment;\r\n" +
                " filename*2=\" 2026.bin\";\r\n" +
                " filename*0*=utf-8'en-US'%E2%82%AC%20%F0%9F;\r\n" +
                " filename*1*=%93%A8-report\r\n" +
                "Content-Transfer-Encoding: base64\r\n\r\n" +
                "AQID\r\n" +
                "--extbound--\r\n";

            const string incompleteMimeRaw =
                "Message-ID: <external-rfc2231-incomplete@example.com>\r\n" +
                "From: Broken <broken@example.com>\r\n" +
                "To: Reader <reader@example.com>\r\n" +
                "Subject: Duplicate disposition header\r\n" +
                "Date: Fri, 22 May 2026 09:05:00 +0000\r\n" +
                "MIME-Version: 1.0\r\n" +
                "Content-Type: multipart/mixed; boundary=brokenbound\r\n\r\n" +
                "--brokenbound\r\n" +
                "Content-Type: text/plain; charset=utf-8\r\n\r\n" +
                "Body\r\n" +
                "--brokenbound\r\n" +
                "Content-Type: application/octet-stream\r\n" +
                "Content-Disposition: attachment; filename=\"one.bin\"\r\n" +
                "Content-Disposition: attachment; filename=\"two.bin\"\r\n\r\n" +
                "AQID\r\n" +
                "--brokenbound--\r\n";

            using var fixture = StoreFixture.Create();
            await fixture.Store.InitializeAsync(CancellationToken.None);

            // 1. Direct EML valid vs incomplete.
            await fixture.Store.UpsertAccountAsync(
                new MailAccount("acct-eml-ext", "EML", "eml@example.com", MailProviderKind.Maildir, false),
                CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync(
                [new MailFolder("acct-eml-ext-inbox", "acct-eml-ext", "Inbox", WellKnownFolder.Inbox, null, 0, 0)],
                CancellationToken.None);

            using var emlDoc = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(mixedRfc2231Raw)),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None);
            Assert.True(emlDoc.HasCompleteProjection);
            var emlId = await LocalMimeImportIdentity.CreateAsync(
                emlDoc, "acct-eml-ext", LocalImportMessageIdFamily.Direct, LegacyMimeIdentityMode.BomAwareEml, CancellationToken.None);
            using var emlWrite = await OwnedMimeImportWrite.CreateAsync(
                emlDoc, emlId.CanonicalId, "acct-eml-ext", "acct-eml-ext-inbox", DateTimeOffset.UnixEpoch,
                emlId.LegacyCandidateIds, null, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(
                LocalImportMessageWriteDisposition.Created,
                (await fixture.Store.ImportMessageBytesAsync(emlWrite.Request, CancellationToken.None)).Disposition);
            var storedEml = await fixture.Store.ReadMessageAsync(emlId.CanonicalId, CancellationToken.None);
            Assert.Equal("€ 📨-report 2026.bin", Assert.Single(storedEml!.Attachments).FileName);

            using var brokenEmlDoc = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(incompleteMimeRaw)),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None);
            Assert.False(brokenEmlDoc.HasCompleteProjection);
            Assert.Contains(brokenEmlDoc.Diagnostics, d => d.Code == MimeImportDiagnosticCode.MalformedStructure);
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalMimeImportIdentity.CreateAsync(
                brokenEmlDoc, "acct-eml-ext", LocalImportMessageIdFamily.Direct, LegacyMimeIdentityMode.BomAwareEml, CancellationToken.None));

            // 2. Apple Mail (.emlx) valid + incomplete projection skip.
            var appleSource = Path.Combine(root, "apple", "Inbox.mbox", "Data", "1", "Messages");
            Directory.CreateDirectory(appleSource);
            await WriteEmlxAsync(Path.Combine(appleSource, "1.emlx"), mixedRfc2231Raw);
            await WriteEmlxAsync(Path.Combine(appleSource, "2.emlx"), incompleteMimeRaw);
            var appleResult = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(Path.Combine(root, "apple")),
                fixture.Store,
                CancellationToken.None);
            Assert.Equal(1, appleResult.ImportedMessages);
            Assert.Equal(1, appleResult.SkippedMessages);
            Assert.Contains(appleResult.Errors, error =>
                error.Contains("MIME projection is incomplete", StringComparison.OrdinalIgnoreCase));
            var appleMessages = await fixture.Store.SearchAsync(
                new MailSearchQuery(string.Empty, [appleResult.Account.Id], null, null, null, null, false, false),
                new PageRequest(0, 10),
                CancellationToken.None);
            var storedApple = await fixture.Store.ReadMessageAsync(Assert.Single(appleMessages.Items).Id, CancellationToken.None);
            Assert.Equal("€ 📨-report 2026.bin", Assert.Single(storedApple!.Attachments).FileName);

            // 3. Thunderbird (mbox + eml) valid + incomplete projection hold.
            var tbProfile = Path.Combine(root, "tb-profile");
            var tbMailDir = Path.Combine(tbProfile, "Mail", "Local Folders");
            Directory.CreateDirectory(tbMailDir);
            await File.WriteAllTextAsync(
                Path.Combine(tbProfile, "prefs.js"),
                """
                user_pref("mail.accountmanager.localfoldersserver", "server1");
                user_pref("mail.server.server1.directory-rel", "[ProfD]Mail/Local Folders");
                user_pref("mail.identity.id1.useremail", "tb@example.com");
                """);
            var mboxContent =
                "From ext@example.com Fri May 22 09:00:00 2026\r\n" + mixedRfc2231Raw + "\r\n" +
                "From broken@example.com Fri May 22 09:05:00 2026\r\n" + incompleteMimeRaw + "\r\n";
            await File.WriteAllTextAsync(Path.Combine(tbMailDir, "Inbox"), mboxContent);

            var tbPlatform = new LocalDevelopmentPlatformServices(Path.Combine(root, "tb-state"));
            var tbRunStore = new ImportRunOutcomeStore(tbPlatform);
            var tbRun = Assert.IsType<ImportRunHandle>(await tbRunStore.StartAsync(
                ImportRunKind.Thunderbird, DateTimeOffset.UtcNow, CancellationToken.None));
            var tbResult = await new ThunderbirdImportService().ImportAsync(
                CreateThunderbirdOptions(tbProfile, ownershipRunFingerprint: tbRun.RunFingerprint),
                fixture.Store,
                CancellationToken.None);
            Assert.Equal(1, tbResult.ImportedMessages);
            Assert.Contains(tbResult.Errors, error =>
                error.Contains("incomplete MIME projection", StringComparison.OrdinalIgnoreCase));
            var tbMessages = await fixture.Store.SearchAsync(
                new MailSearchQuery(string.Empty, [tbResult.Account.Id], null, null, null, null, false, false),
                new PageRequest(0, 10),
                CancellationToken.None);
            var storedTb = await fixture.Store.ReadMessageAsync(Assert.Single(tbMessages.Items).Id, CancellationToken.None);
            Assert.Equal("€ 📨-report 2026.bin", Assert.Single(storedTb!.Attachments).FileName);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private sealed class GmailRawCaptureHandler(Action<string> onRawMime) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var encoded = doc.RootElement.GetProperty("raw").GetString()!;
            var padded = encoded.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var decodedMime = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            onRawMime(decodedMime);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("{\"id\":\"gmail-rfc2231-1\"}", Encoding.UTF8, "application/json")
            };
        }
    }

    private static Task WriteThunderbirdPrefsAsync(string profileDirectory, string relativeMailPath = "Mail/example.test") =>
        File.WriteAllTextAsync(
            Path.Combine(profileDirectory, "prefs.js"),
            $"""
            user_pref("mail.accountmanager.accounts", "account1");
            user_pref("mail.account.account1.server", "server1");
            user_pref("mail.server.server1.directory-rel", "[ProfD]{relativeMailPath}");
            """);

    private static async Task WriteEmlxAsync(string path, string rawMessage)
    {
        var bytes = Encoding.UTF8.GetBytes(
            rawMessage.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));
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
                <key>StopEvaluatingRules</key><false/>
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

    private static ThunderbirdImportOptions CreateThunderbirdOptions(
        string profileDirectory,
        int? maxMessages = null,
        string? ownershipRunFingerprint = null) =>
        new(profileDirectory, MaxMessages: maxMessages, OwnershipRunFingerprint: ownershipRunFingerprint ?? Guid.NewGuid().ToString("N")[..24])
        {
            SourceRunStartedAtUtc = DateTimeOffset.UtcNow
        };

    private static string CreateCanonicalTempDirectory(string prefix)
    {
        var raw = Directory.CreateTempSubdirectory(prefix).FullName;
        var full = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return Path.GetFullPath(raw);

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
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
            var root = CreateCanonicalTempDirectory("tapal-import-store-");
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
