using System.Buffers.Binary;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class LocalStoreTests
{
    [Theory]
    [InlineData("legacy-alpha@example.com", "<legacy-alpha@example.com>")]
    [InlineData("<legacy-alpha@example.com>", "legacy-alpha@example.com")]
    public void Legacy_import_candidates_include_wrapped_and_unwrapped_message_ids(
        string sourceIdentity,
        string expectedCandidate)
    {
        var candidates = LocalImportLegacyMessageIds.Create(
            LocalImportMessageIdFamily.AppleMail,
            sourceIdentity);

        Assert.Contains(expectedCandidate, candidates);
        Assert.InRange(candidates.Count, 1, LocalImportLegacyMessageIds.MaximumCandidateCount);
    }

    [Fact]
    public async Task Corrupt_database_fails_closed_without_replacing_recovery_evidence()
    {
        var root = Directory.CreateTempSubdirectory("tapal-corrupt-store-").FullName;
        var databasePath = Path.Combine(root, "tapal.db");
        var corruptBytes = Encoding.UTF8.GetBytes("not-a-sqlite-database");
        await File.WriteAllBytesAsync(databasePath, corruptBytes);
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            var exception = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => store.InitializeAsync(CancellationToken.None));

            Assert.Equal(LocalStoreFailureKind.Unavailable, exception.Kind);
            Assert.Contains("could not confirm", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(root, exception.Message, StringComparison.Ordinal);
            Assert.Equal(corruptBytes, await File.ReadAllBytesAsync(databasePath));
            Assert.Equal(new[] { "tapal.db", "tapal.db.lifecycle.lock" },
                Directory.EnumerateFiles(root, "tapal.db*").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Confirmed_rebuild_preserves_corrupt_cache_and_creates_a_healthy_empty_store()
    {
        SqliteRuntime.Initialize();
        var root = Directory.CreateTempSubdirectory("tapal-rebuild-store-").FullName;
        var databasePath = Path.Combine(root, "tapal.db");
        var blobRoot = Path.Combine(root, "blobs");
        var malformedWal = Encoding.ASCII.GetBytes("incomplete-wal");
        await using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString()))
        {
            await seed.OpenAsync();
            await using var command = seed.CreateCommand();
            command.CommandText = "CREATE TABLE schema_migrations(id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        var databaseBytes = await File.ReadAllBytesAsync(databasePath);
        Directory.CreateDirectory(blobRoot);
        await File.WriteAllBytesAsync(databasePath + "-wal", malformedWal);
        await File.WriteAllTextAsync(Path.Combine(blobRoot, "evidence.eml"), "preserve me");
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    blobRoot,
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));
            var initFailure = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => store.InitializeAsync(CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Corrupt, initFailure.Kind);

            var result = await store.PreserveAndRebuildAsync(CancellationToken.None);
            var health = await store.CheckHealthAsync(CancellationToken.None);
            var recoveryDirectory = Path.Combine(root, "recovery", result.RecoveryId);

            Assert.True(health.DatabaseAvailable);
            Assert.Equal(3, result.PreservedItemCount);
            Assert.Equal(databaseBytes, await File.ReadAllBytesAsync(Path.Combine(recoveryDirectory, "database", "tapal.db")));
            Assert.Equal(malformedWal, await File.ReadAllBytesAsync(Path.Combine(recoveryDirectory, "database", "tapal.db-wal")));
            Assert.Equal("preserve me", await File.ReadAllTextAsync(Path.Combine(recoveryDirectory, "blobs", "evidence.eml")));
            Assert.True(File.Exists(Path.Combine(recoveryDirectory, "recovery.json")));
            Assert.True(File.Exists(databasePath));
            Assert.True(Directory.Exists(blobRoot));
            Assert.DoesNotContain(root, result.RecoveryId, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Invalid_wal_header_fails_closed_and_is_preserved_for_recovery()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.Store.InitializeAsync(CancellationToken.None);
        SqliteConnection.ClearAllPools();
        var walPath = fixture.DatabasePath + "-wal";
        var corruptWal = Enumerable.Repeat((byte)0xA5, 32).ToArray();
        await File.WriteAllBytesAsync(walPath, corruptWal);
        var reopened = new SqliteLocalMailStore(
            new TapalStoreOptions(
                fixture.DatabasePath,
                fixture.BlobRoot,
                EncryptAtRest: false,
                EnableFullTextSearch: true),
            fixture.SecretStore);

        var exception = await Assert.ThrowsAsync<LocalStoreFailureException>(
            () => reopened.InitializeAsync(CancellationToken.None));

        Assert.Equal(LocalStoreFailureKind.Corrupt, exception.Kind);
        Assert.Equal(corruptWal, await File.ReadAllBytesAsync(walPath));
        Assert.True(File.Exists(fixture.DatabasePath));
    }

    [Fact]
    public async Task Atomic_raw_mime_write_preserves_existing_file_when_replacement_runs_out_of_space()
    {
        var root = Directory.CreateTempSubdirectory("tapal-atomic-blob-").FullName;
        try
        {
            var store = new AttachmentBlobStore(root);
            var storageKey = await store.SaveRawMimeAsync(
                "message-1",
                new MemoryStream(Encoding.UTF8.GetBytes("original")),
                CancellationToken.None);

            var exception = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                store.SaveRawMimeAsync(
                    "message-1",
                    new FailingReadStream(Encoding.UTF8.GetBytes("partial")),
                    CancellationToken.None));

            Assert.Equal(LocalStoreFailureKind.DiskFull, exception.Kind);
            Assert.Equal("original", Encoding.UTF8.GetString((await store.ReadBytesAsync(storageKey, CancellationToken.None))!));
            Assert.DoesNotContain(
                Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories),
                path => path.EndsWith(".tmp", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Store_initializes_schema_fts_and_encryption_key()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: true);

        await fixture.Store.InitializeAsync(CancellationToken.None);
        await fixture.Store.InitializeAsync(CancellationToken.None);

        var health = await fixture.Store.CheckHealthAsync(CancellationToken.None);
        var migrations = await fixture.Store.GetAppliedMigrationsAsync(CancellationToken.None);
        var key = await fixture.SecretStore.ReadAsync("tapal.local-store.key", CancellationToken.None);
        var blobKey = await fixture.SecretStore.ReadAsync(
            "tapal.local-store.key.blobs.v1",
            CancellationToken.None);

        Assert.True(health.DatabaseAvailable);
        Assert.True(health.FullTextSearchAvailable);
        Assert.True(health.EncryptionAvailable);
        Assert.Equal(
            SqliteSchema.Migrations.Select(migration => migration.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            migrations);
        Assert.False(string.IsNullOrWhiteSpace(key));
        Assert.False(string.IsNullOrWhiteSpace(blobKey));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(fixture.DatabasePath));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(fixture.DatabasePath)!));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(fixture.BlobRoot));
            foreach (var sidecar in new[] { fixture.DatabasePath + "-wal", fixture.DatabasePath + "-shm" })
            {
                if (File.Exists(sidecar))
                {
                    Assert.Equal(
                        UnixFileMode.UserRead | UnixFileMode.UserWrite,
                        File.GetUnixFileMode(sidecar));
                }
            }
        }
    }

    [Fact]
    public async Task Legacy_import_alias_requires_exact_scope_and_content_and_survives_restart_lookup()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: true);
        const string accountId = "apple-mail-legacy-account";
        const string folderId = "apple-mail-legacy-inbox";
        const string sourceIdentity = "<legacy-alpha@example.com>";
        const string canonicalId = "apple-import-canonical";
        const string raw = """
            Message-ID: <legacy-alpha@example.com>
            From: Archive <archive@example.com>
            To: Reader <reader@example.com>
            Subject: Legacy alpha import
            Date: Fri, 22 May 2026 09:00:00 +0000

            Preserve this exact imported message.
            """;
        await fixture.Store.UpsertAccountAsync(
            new MailAccount(accountId, "Legacy Apple Mail", "imported@local", MailProviderKind.AppleMailImport, true),
            CancellationToken.None);
        await fixture.Store.UpsertFoldersAsync(
            [new MailFolder(folderId, accountId, "Inbox", WellKnownFolder.Inbox, "Inbox", 1, 0)],
            CancellationToken.None);
        await fixture.Store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    sourceIdentity,
                    accountId,
                    folderId,
                    "Archive <archive@example.com>",
                    ["Reader <reader@example.com>"],
                    [],
                    "Legacy alpha import",
                    "Preserve this exact imported message.",
                    new DateTimeOffset(2026, 5, 22, 9, 0, 0, TimeSpan.Zero),
                    true,
                    false,
                    false,
                    sourceIdentity,
                    sourceIdentity),
                "Preserve this exact imported message.",
                null,
                [],
                [],
                false),
            string.Empty,
            CancellationToken.None);
        await fixture.Store.SaveRawMimeAsync(
            sourceIdentity,
            new MemoryStream(Encoding.UTF8.GetBytes(raw)),
            CancellationToken.None);
        var fingerprint = LocalImportFingerprint.ForMessageRaw(raw);

        var resolved = await fixture.Store.ResolveLocalImportMessageIdAsync(
            canonicalId,
            LocalImportLegacyMessageIds.Create(LocalImportMessageIdFamily.AppleMail, sourceIdentity),
            accountId,
            folderId,
            fingerprint,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var resolvedFromDurableAlias = await fixture.Store.ResolveLocalImportMessageIdAsync(
            canonicalId,
            [],
            accountId,
            folderId,
            fingerprint,
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationToken.None);
        var wrongScope = await fixture.Store.ResolveLocalImportMessageIdAsync(
            "apple-import-wrong-scope",
            [sourceIdentity],
            "another-account",
            folderId,
            fingerprint,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var wrongContent = await fixture.Store.ResolveLocalImportMessageIdAsync(
            "apple-import-wrong-content",
            [sourceIdentity],
            accountId,
            folderId,
            LocalImportFingerprint.ForMessageRaw(raw + "\nchanged"),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(sourceIdentity, resolved);
        Assert.Equal(sourceIdentity, resolvedFromDurableAlias);
        Assert.Null(wrongScope);
        Assert.Null(wrongContent);
        Assert.Null(await fixture.Store.ReadMessageAsync(canonicalId, CancellationToken.None));
        Assert.NotNull(await fixture.Store.ReadMessageAsync(sourceIdentity, CancellationToken.None));
    }

    [Fact]
    public async Task Encrypted_store_authenticates_raw_mime_and_attachment_blobs_without_plaintext()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: true);
        await fixture.SeedAccountAsync();
        var summary = TestMessage(
            "blob-private",
            "Private blob subject",
            "Private blob preview",
            DateTimeOffset.UtcNow,
            "provider-blob-private");
        await fixture.Store.UpsertMessageAsync(
            new MailMessage(
                summary,
                "Private message body",
                "<p>Private message body</p>",
                [new MimePart("text/plain", null, 20, "parts/private.txt")],
                [],
                false),
            string.Empty,
            CancellationToken.None);
        const string rawMime = "From: private@example.com\r\nSubject: Private blob subject\r\n\r\nPrivate raw MIME body";
        const string attachmentText = "Private attachment payload";

        await fixture.Store.SaveRawMimeAsync(
            summary.Id,
            new MemoryStream(Encoding.UTF8.GetBytes(rawMime)),
            CancellationToken.None);
        var attachment = await fixture.Store.SaveAttachmentAsync(
            summary.Id,
            "private-note.txt",
            "text/plain",
            new MemoryStream(Encoding.UTF8.GetBytes(attachmentText)),
            CancellationToken.None);

        var rawPath = Assert.Single(Directory.GetFiles(Path.Combine(fixture.BlobRoot, "raw"), "generic-raw-*.eml"));
        var attachmentPath = Path.Combine(fixture.BlobRoot, attachment.StorageKey);
        var rawFile = await File.ReadAllBytesAsync(rawPath);
        var attachmentFile = await File.ReadAllBytesAsync(attachmentPath);
        Assert.Equal("TAPBLB02", Encoding.ASCII.GetString(rawFile, 0, 8));
        Assert.Equal("TAPBLB02", Encoding.ASCII.GetString(attachmentFile, 0, 8));
        var rawFirstRecordLength = BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(20, sizeof(int)));
        var rawTerminalOffset = 20 + sizeof(int) + rawFirstRecordLength + 16;
        Assert.Equal(
            -1,
            BinaryPrimitives.ReadInt32LittleEndian(rawFile.AsSpan(rawTerminalOffset, sizeof(int))));
        Assert.Equal(rawTerminalOffset + sizeof(int) + 1 + 16, rawFile.Length);
        Assert.DoesNotContain(rawMime, Encoding.UTF8.GetString(rawFile), StringComparison.Ordinal);
        Assert.DoesNotContain(attachmentText, Encoding.UTF8.GetString(attachmentFile), StringComparison.Ordinal);
        Assert.Equal(rawMime, await fixture.Store.ReadRawMimeAsync(summary.Id, CancellationToken.None));
        Assert.Equal(
            attachmentText,
            Encoding.UTF8.GetString((await fixture.Store.ReadAttachmentAsync(attachment.Id, CancellationToken.None))!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(rawPath));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(attachmentPath));
        }

        attachmentFile[30] ^= 0x01;
        await File.WriteAllBytesAsync(attachmentPath, attachmentFile);
        var tampered = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
            fixture.Store.ReadAttachmentAsync(attachment.Id, CancellationToken.None));
        Assert.Equal(LocalStoreFailureKind.Corrupt, tampered.Kind);
        Assert.Equal(attachmentFile, await File.ReadAllBytesAsync(attachmentPath));
    }

    [Fact]
    public async Task Encrypted_blob_first_key_observation_refuses_a_file_as_blob_root()
    {
        var root = Directory.CreateTempSubdirectory("tapal-blob-root-type-").FullName;
        try
        {
            var blobRoot = Path.Combine(root, "blobs");
            const string sentinel = "Retain this wrong-type root without issuing a key.";
            const string keyName = "tapal.test.blob-root-type.key.v1";
            await File.WriteAllTextAsync(blobRoot, sentinel);
            var secrets = new InMemorySecretStore();
            var store = new AttachmentBlobStore(blobRoot, secrets, encryptAtRest: true, keyName);

            var failure = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                store.InitializeEncryptionAsync(CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Corrupt, failure.Kind);
            Assert.Null(await secrets.ReadAsync(keyName, CancellationToken.None));
            Assert.Equal(sentinel, await File.ReadAllTextAsync(blobRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Encrypted_blob_first_key_observation_allows_a_known_absent_root_under_an_existing_parent(
        int trailingSeparatorCount)
    {
        var root = Directory.CreateTempSubdirectory("tapal-blob-root-absent-").FullName;
        try
        {
            var blobRoot = Path.Combine(root, "blobs");
            const string keyName = "tapal.test.blob-root-absent.key.v1";
            var secrets = new InMemorySecretStore();
            var store = new AttachmentBlobStore(
                blobRoot + new string(Path.DirectorySeparatorChar, trailingSeparatorCount),
                secrets, encryptAtRest: true, keyName);

            await store.InitializeEncryptionAsync(CancellationToken.None);
            Assert.NotNull(await secrets.ReadAsync(keyName, CancellationToken.None));
            Assert.False(Directory.Exists(blobRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_blob_missing_key_refuses_a_dot_spelled_existing_root(bool parentDot)
    {
        var root = Directory.CreateTempSubdirectory("tapal-blob-root-dot-").FullName;
        try
        {
            const string keyName = "tapal.test.blob-root-dot.key.v1";
            var secrets = new InMemorySecretStore();
            var firstStore = new AttachmentBlobStore(root, secrets, encryptAtRest: true, keyName);
            await firstStore.InitializeEncryptionAsync(CancellationToken.None);
            var saved = await firstStore.SaveAttachmentAsync(
                "dot-message", "private.txt", "text/plain",
                new MemoryStream(Encoding.UTF8.GetBytes("Original encrypted payload")),
                CancellationToken.None);
            var payloadPath = firstStore.ResolveStorageKey(saved.StorageKey);
            var originalCiphertext = await File.ReadAllBytesAsync(payloadPath);
            Assert.Equal("TAPBLB02", Encoding.ASCII.GetString(originalCiphertext, 0, 8));
            await secrets.DeleteAsync(keyName, CancellationToken.None);

            var spelledRoot = parentDot
                ? Path.Combine(root, "child", "..")
                : Path.Combine(root, ".");
            if (parentDot)
                Directory.CreateDirectory(Path.Combine(root, "child"));
            var secondStore = new AttachmentBlobStore(spelledRoot, secrets, encryptAtRest: true, keyName);

            var failure = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                secondStore.InitializeEncryptionAsync(CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Corrupt, failure.Kind);
            Assert.Null(await secrets.ReadAsync(keyName, CancellationToken.None));
            Assert.Equal(originalCiphertext, await File.ReadAllBytesAsync(payloadPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Encrypted_blob_missing_key_and_path_swap_fail_closed_while_legacy_plaintext_migrates()
    {
        var root = Directory.CreateTempSubdirectory("tapal-encrypted-blob-tests-").FullName;
        try
        {
            var secrets = new InMemorySecretStore();
            const string keyName = "tapal.test.blobs.key.v1";
            var store = new AttachmentBlobStore(root, secrets, encryptAtRest: true, keyName);
            await store.InitializeEncryptionAsync(CancellationToken.None);
            var first = await store.SaveAttachmentAsync(
                "message-one",
                "private.txt",
                "text/plain",
                new MemoryStream(Encoding.UTF8.GetBytes("First private payload")),
                CancellationToken.None);
            var second = await store.SaveAttachmentAsync(
                "message-two",
                "private.txt",
                "text/plain",
                new MemoryStream(Encoding.UTF8.GetBytes("Second private payload")),
                CancellationToken.None);
            var firstPath = store.ResolveStorageKey(first.StorageKey);
            var secondPath = store.ResolveStorageKey(second.StorageKey);
            var secondOriginal = await File.ReadAllBytesAsync(secondPath);
            await File.WriteAllBytesAsync(secondPath, await File.ReadAllBytesAsync(firstPath));

            var swapped = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                store.ReadBytesAsync(second.StorageKey, CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Corrupt, swapped.Kind);
            await File.WriteAllBytesAsync(secondPath, secondOriginal);
            await secrets.DeleteAsync(keyName, CancellationToken.None);

            var missingKey = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                new AttachmentBlobStore(root, secrets, encryptAtRest: true, keyName)
                    .InitializeEncryptionAsync(CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Corrupt, missingKey.Kind);
            Assert.Equal(secondOriginal, await File.ReadAllBytesAsync(secondPath));

            var legacyRoot = Path.Combine(root, "legacy");
            var legacySecrets = new InMemorySecretStore();
            var legacyStore = new AttachmentBlobStore(
                legacyRoot,
                legacySecrets,
                encryptAtRest: true,
                "tapal.test.legacy-blobs.key.v1");
            var legacyKey = Path.Combine("raw", "legacy.eml");
            var legacyPath = legacyStore.ResolveStorageKey(legacyKey);
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            await File.WriteAllTextAsync(legacyPath, "Legacy private MIME");
            await legacyStore.InitializeEncryptionAsync(CancellationToken.None);

            Assert.Equal(
                "Legacy private MIME",
                Encoding.UTF8.GetString((await legacyStore.ReadBytesAsync(legacyKey, CancellationToken.None))!));
            Assert.Equal("Legacy private MIME", await File.ReadAllTextAsync(legacyPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Pim_source_account_migration_preserves_legacy_rows_as_unowned()
    {
        var root = Directory.CreateTempSubdirectory("tapal-pim-source-migration-").FullName;
        var databasePath = Path.Combine(root, "tapal.db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                foreach (var migration in SqliteSchema.Migrations.Take(18))
                {
                    await using var migrationCommand = connection.CreateCommand();
                    migrationCommand.CommandText = migration.Sql;
                    await migrationCommand.ExecuteNonQueryAsync();
                    await using var recordCommand = connection.CreateCommand();
                    recordCommand.CommandText =
                        "INSERT INTO schema_migrations (id, applied_at_utc) VALUES ($id, $appliedAt);";
                    recordCommand.Parameters.AddWithValue("$id", migration.Id);
                    recordCommand.Parameters.AddWithValue("$appliedAt", "2026-07-13T00:00:00.0000000+00:00");
                    await recordCommand.ExecuteNonQueryAsync();
                }

                await using var seedCommand = connection.CreateCommand();
                seedCommand.CommandText = """
                    INSERT INTO contacts (
                        id, display_name, email_json, organization, notes,
                        is_favorite, external_uid, photo_uri)
                    VALUES (
                        'legacy-contact', 'Legacy Contact', '["legacy@example.com"]',
                        NULL, NULL, 0, NULL, NULL);
                    INSERT INTO calendar_events (
                        id, external_uid, summary, starts_at_utc, ends_at_utc,
                        location, organizer_email, attendee_json, recurrence_rule,
                        reminder_minutes_before, time_zone_id, availability_status,
                        recurrence_parent_id, recurrence_original_starts_at_utc,
                        recurrence_exception_kind, reminder_offsets_json)
                    VALUES (
                        'legacy-event', NULL, 'Legacy event',
                        '2026-07-13T09:00:00.0000000+00:00',
                        '2026-07-13T10:00:00.0000000+00:00',
                        NULL, NULL, '[]', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
                    """;
                await seedCommand.ExecuteNonQueryAsync();
            }

            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            var contact = Assert.Single((await store.ListContactsAsync(
                new ContactQuery("Legacy Contact", 10),
                new PageRequest(0, 10),
                CancellationToken.None)).Items);
            var calendarEvent = Assert.Single((await store.ListCalendarEventsAsync(
                new CalendarEventQuery(null, null, "Legacy event"),
                new PageRequest(0, 10),
                CancellationToken.None)).Items);
            var migrations = await store.GetAppliedMigrationsAsync(CancellationToken.None);

            Assert.Null(contact.SourceAccountId);
            Assert.Null(calendarEvent.SourceAccountId);
            Assert.Contains(SqliteSchema.PersonalInformationSourceAccountMigrationId, migrations);
            Assert.Equal(SqliteSchema.Migrations[^1].Id, migrations[^1]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Provider_neutral_payload_codec_enforces_operation_contract()
    {
        var location = new RemoteMessageLocation("INBOX", "42");
        var payload = new MarkReadMailOperation(location, IsRead: true);
        var operation = new QueuedMailOperation(
            "op-read",
            MessageOperationKind.MarkRead,
            "acct-1",
            "msg-1",
            DateTimeOffset.UtcNow,
            ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.MarkRead, payload),
            AttemptCount: 0);

        var roundtripped = ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(operation);

        Assert.Equal("42", roundtripped.Message.ProviderMessageId);
        Assert.Throws<InvalidOperationException>(() =>
            ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.MarkRead, new { messageId = "msg-1" }));
        Assert.Throws<InvalidOperationException>(() =>
            ProviderNeutralMailOperationPayloads.Deserialize<FlagMailOperation>(operation));
    }

    [Fact]
    public async Task Store_persists_agent_audit_events()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        var older = new AgentAuditEvent(
            "audit-1",
            DateTimeOffset.Parse("2026-06-13T10:00:00Z"),
            "client-1",
            "Codex",
            "mcp",
            "mail_accounts",
            "allowed",
            "Listed accounts");
        var newer = new AgentAuditEvent(
            "audit-2",
            DateTimeOffset.Parse("2026-06-13T10:05:00Z"),
            "client-1",
            "Codex",
            "mcp",
            "mail_compose",
            "denied",
            "Client cannot send mail");

        await fixture.Store.AppendAgentAuditEventAsync(older, CancellationToken.None);
        await fixture.Store.AppendAgentAuditEventAsync(newer, CancellationToken.None);

        var events = await fixture.Store.ListAgentAuditEventsAsync(10, CancellationToken.None);
        var reopened = new SqliteLocalMailStore(
            new TapalStoreOptions(
                Path.Combine(fixture.Root, "tapal.db"),
                Path.Combine(fixture.Root, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true),
            fixture.SecretStore);
        var reloaded = await reopened.ListAgentAuditEventsAsync(10, CancellationToken.None);

        Assert.Equal(["audit-2", "audit-1"], events.Select(auditEvent => auditEvent.Id).ToArray());
        Assert.Equal("mail_compose", reloaded[0].Action);
        Assert.Equal("denied", reloaded[0].Outcome);
    }

    [Fact]
    public async Task Persistent_mcp_audit_sink_records_recent_and_durable_events()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        var sink = new PersistentMcpAuditSink(fixture.Store);
        var auditEvent = new McpAuditEvent(
            DateTimeOffset.Parse("2026-06-13T10:15:00Z"),
            "client-1",
            "Codex",
            "mail_read",
            "allowed",
            "Read message fixture-001");

        await sink.RecordAsync(auditEvent, CancellationToken.None);

        var recent = Assert.Single(sink.Snapshot());
        var durable = Assert.Single(await fixture.Store.ListAgentAuditEventsAsync(10, CancellationToken.None));
        Assert.Equal("mail_read", recent.ToolName);
        Assert.Equal("mcp", durable.Surface);
        Assert.Equal("mail_read", durable.Action);
        Assert.Equal("Codex", durable.ClientDisplayName);
    }

    [Fact]
    public async Task Store_roundtrips_message_raw_mime_attachment_search_and_operation_queue()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();

        var summary = TestMessage(
            id: "msg/1",
            subject: "Quarterly invoice",
            bodyPreview: "Please review the Q4 invoice and payment notes.",
            date: DateTimeOffset.Parse("2026-05-22T09:30:00Z"),
            providerMessageId: "provider-msg-1");
        var message = new MailMessage(
            Summary: summary,
            PlainTextBody: "Full invoice body",
            HtmlBody: "<p>Full invoice body</p>",
            Parts:
            [
                new("text/plain", null, 17, "parts/msg-1.txt")
            ],
            Attachments: [],
            IsBodyTruncated: false);

        await fixture.Store.UpsertMessageAsync(message, "raw/msg-1.eml", CancellationToken.None);
        await fixture.Store.SaveRawMimeAsync(
            summary.Id,
            new MemoryStream(Encoding.UTF8.GetBytes("Subject: Quarterly invoice\r\n\r\nBody")),
            CancellationToken.None);
        var attachment = await fixture.Store.SaveAttachmentAsync(
            summary.Id,
            "../invoice.pdf",
            "application/pdf",
            new MemoryStream([1, 2, 3, 4]),
            CancellationToken.None);
        var pending = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "op-1",
                Kind: MessageOperationKind.Archive,
                AccountId: "acct-1",
                MessageId: summary.Id,
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Archive,
                    new ArchiveMailOperation(new RemoteMessageLocation("INBOX", "provider-msg-1"), "Archive")),
                AttemptCount: 0),
            CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Store.EnqueueOperationAsync(pending with { Id = "op-unadmitted" }, CancellationToken.None));

        var list = await fixture.Store.ListMessagesAsync(
            "acct-1",
            "folder-inbox",
            new PageRequest(0, 10),
            CancellationToken.None);
        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: "invoice",
                AccountIds: ["acct-1"],
                FolderId: "folder-inbox",
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);
        var read = await fixture.Store.ReadMessageAsync(summary.Id, CancellationToken.None);
        var rawMime = await fixture.Store.ReadRawMimeAsync(summary.Id, CancellationToken.None);
        var attachmentBytes = await fixture.Store.ReadAttachmentAsync(attachment.Id, CancellationToken.None);
        var operations = await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None);

        Assert.Equal(1, list.Total);
        Assert.Equal(1, search.Total);
        Assert.NotNull(read);
        Assert.Equal("provider-msg-1", read.Summary.ProviderMessageId);
        Assert.Equal("provider-msg-1", list.Items.Single().ProviderMessageId);
        Assert.Equal("Full invoice body", read.PlainTextBody);
        Assert.Contains("Subject: Quarterly invoice", rawMime, StringComparison.Ordinal);
        Assert.Single(read.Attachments);
        Assert.Equal("invoice.pdf", attachment.FileName);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, attachmentBytes);
        Assert.Equal("op-1", pending.Id);
        Assert.Single(operations);
    }

    [Fact]
    public async Task Attachment_memory_is_searchable_paged_scoped_and_reports_duplicate_local_state()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();

        var firstSummary = TestMessage(
            id: "attachment-memory-1",
            subject: "Quarterly board packet",
            bodyPreview: "First board packet",
            date: DateTimeOffset.Parse("2026-07-16T09:30:00Z"));
        var secondSummary = TestMessage(
            id: "attachment-memory-2",
            subject: "Quarterly board packet copy",
            bodyPreview: "Second board packet",
            date: DateTimeOffset.Parse("2026-07-15T09:30:00Z"));
        await fixture.Store.UpsertMessageAsync(
            new MailMessage(firstSummary, "First", null, [], [], false),
            "raw/attachment-memory-1.eml",
            CancellationToken.None);
        await fixture.Store.UpsertMessageAsync(
            new MailMessage(secondSummary, "Second", null, [], [], false),
            "raw/attachment-memory-2.eml",
            CancellationToken.None);

        var content = Encoding.UTF8.GetBytes("same board packet content");
        var firstAttachment = await fixture.Store.SaveAttachmentAsync(
            firstSummary.Id,
            "forecast-q3.pdf",
            "application/pdf",
            new MemoryStream(content),
            CancellationToken.None);
        await fixture.Store.SaveAttachmentAsync(
            secondSummary.Id,
            "forecast-copy.pdf",
            "application/pdf",
            new MemoryStream(content),
            CancellationToken.None);

        var firstPage = await fixture.Store.SearchAttachmentsAsync(
            new AttachmentMemoryQuery("forecast", ["acct-1"], "application/"),
            new PageRequest(0, 1),
            CancellationToken.None);
        var secondPage = await fixture.Store.SearchAttachmentsAsync(
            new AttachmentMemoryQuery("Quarterly", ["acct-1"]),
            new PageRequest(1, 1),
            CancellationToken.None);
        var wrongAccount = await fixture.Store.SearchAttachmentsAsync(
            new AttachmentMemoryQuery(string.Empty, ["other-account"]),
            new PageRequest(0, 20),
            CancellationToken.None);

        Assert.Equal(2, firstPage.Total);
        Assert.True(firstPage.HasMore);
        var first = Assert.Single(firstPage.Items);
        Assert.Equal("attachment-memory-1", first.MessageId);
        Assert.Equal("Personal", first.AccountDisplayName);
        Assert.Equal("reader@example.com", first.AccountAddress);
        Assert.Equal(2, first.MatchingContentCount);
        Assert.True(first.IsAvailableLocally);
        Assert.Equal(2, secondPage.Total);
        Assert.Single(secondPage.Items);
        Assert.Empty(wrongAccount.Items);

        await fixture.Store.UpsertMessageSummariesAsync(
            [firstSummary with { Subject = "Executive packet renamed" }],
            CancellationToken.None);
        var updatedSubject = await fixture.Store.SearchAttachmentsAsync(
            new AttachmentMemoryQuery("Executive", ["acct-1"]),
            new PageRequest(0, 20),
            CancellationToken.None);
        Assert.Equal("attachment-memory-1", Assert.Single(updatedSubject.Items).MessageId);

        var firstBlobPath = Path.Combine(fixture.BlobRoot, firstAttachment.StorageKey);
        await File.WriteAllTextAsync(firstBlobPath, "tampered attachment content");
        Assert.Null(await fixture.Store.ReadAttachmentAsync(firstAttachment.Id, CancellationToken.None));

        File.Delete(firstBlobPath);
        var missing = await fixture.Store.SearchAttachmentsAsync(
            new AttachmentMemoryQuery("forecast-q3", []),
            new PageRequest(0, 20),
            CancellationToken.None);
        Assert.False(Assert.Single(missing.Items).IsAvailableLocally);
    }

    [Fact]
    public async Task Store_keeps_scheduled_operations_visible_but_not_replayable_until_due()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();

        var now = DateTimeOffset.UtcNow;
        var sendPayload = ProviderNeutralMailOperationPayloads.Serialize(
            MessageOperationKind.Send,
            new SendMailRequest("reader@example.com", ["to@example.com"], [], [], "Subject", "Body", null, []));
        var future = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "send-11111111111111111111111111111111",
                Kind: MessageOperationKind.Send,
                AccountId: "acct-1",
                MessageId: null,
                CreatedAt: now,
                SerializedPayload: sendPayload,
                AttemptCount: 0,
                AvailableAt: now.AddHours(1)),
            CancellationToken.None);
        var due = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "send-22222222222222222222222222222222",
                Kind: MessageOperationKind.Send,
                AccountId: "acct-1",
                MessageId: null,
                CreatedAt: now,
                SerializedPayload: sendPayload,
                AttemptCount: 0,
                AvailableAt: now.AddMinutes(-1)),
            CancellationToken.None);

        var replayable = await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None);
        var visible = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        var targeted = await fixture.Store.ReadQueuedOperationsAsync(
            [future.Id, due.Id, "missing-operation"],
            CancellationToken.None);

        Assert.Equal(due.Id, Assert.Single(replayable).Id);
        Assert.Equal([due.Id, future.Id], visible.Select(operation => operation.Id).ToArray());
        Assert.Equal([due.Id, future.Id], targeted.Select(operation => operation.Id).ToArray());

        Assert.True(await fixture.Store.CancelOperationAsync(future.Id, now, CancellationToken.None));
        Assert.False(await fixture.Store.CancelOperationAsync(future.Id, now, CancellationToken.None));

        var afterCancel = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        var targetedAfterCancel = await fixture.Store.ReadQueuedOperationsAsync(
            [future.Id, due.Id],
            CancellationToken.None);
        Assert.DoesNotContain(afterCancel, operation => operation.Id == future.Id);
        Assert.Contains(afterCancel, operation => operation.Id == due.Id);
        Assert.Equal([due.Id], targetedAfterCancel.Select(operation => operation.Id).ToArray());
    }

    [Fact]
    public async Task Store_claims_provider_operations_once_and_requires_the_current_lease_owner()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "claim-once",
                Kind: MessageOperationKind.MarkRead,
                AccountId: "acct-1",
                MessageId: "msg-1",
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: "{}",
                AttemptCount: 0),
            CancellationToken.None);
        var claimedAt = DateTimeOffset.UtcNow;

        var claims = await Task.WhenAll(
            fixture.Store.ClaimPendingOperationsAsync(
                "acct-1",
                1,
                "owner-a",
                claimedAt,
                claimedAt.AddMinutes(5),
                CancellationToken.None),
            fixture.Store.ClaimPendingOperationsAsync(
                "acct-1",
                1,
                "owner-b",
                claimedAt,
                claimedAt.AddMinutes(5),
                CancellationToken.None));

        var claimed = Assert.Single(claims.SelectMany(items => items));
        Assert.Equal(operation.Id, claimed.Id);
        Assert.Empty(await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None));
        Assert.Contains(
            await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None),
            item => item.Id == operation.Id);

        var winningOwner = claims[0].Count == 1 ? "owner-a" : "owner-b";
        var losingOwner = winningOwner == "owner-a" ? "owner-b" : "owner-a";
        Assert.False(await fixture.Store.MarkClaimedOperationCompletedAsync(
            operation.Id,
            losingOwner,
            DateTimeOffset.UtcNow,
            CancellationToken.None));
        Assert.True(await fixture.Store.MarkClaimedOperationCompletedAsync(
            operation.Id,
            winningOwner,
            DateTimeOffset.UtcNow,
            CancellationToken.None));
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Store_recovers_expired_replay_lease_and_rejects_stale_completion()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "recover-lease",
                Kind: MessageOperationKind.Archive,
                AccountId: "acct-1",
                MessageId: "msg-1",
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Archive,
                    new ArchiveMailOperation(new RemoteMessageLocation("INBOX", "provider-msg-1"), "Archive")),
                AttemptCount: 0),
            CancellationToken.None);
        const string beforeRestartOwner = "imap-smtp:acct-1:1001:11111111111111111111111111111111";
        const string afterRestartOwner = "imap-smtp:acct-1:1002:22222222222222222222222222222222";
        var firstClaimAt = DateTimeOffset.UtcNow;
        var firstClaim = await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            beforeRestartOwner,
            firstClaimAt,
            firstClaimAt.AddMilliseconds(20),
            CancellationToken.None);
        Assert.Equal(operation.Id, Assert.Single(firstClaim).Id);

        var restartedAt = firstClaimAt.AddSeconds(1);
        var restartedClaim = await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            afterRestartOwner,
            restartedAt,
            restartedAt.AddMinutes(5),
            CancellationToken.None);

        var recovered = Assert.Single(restartedClaim);
        Assert.Equal(operation.Id, recovered.Id);
        Assert.Equal(1, recovered.AttemptCount);
        Assert.Contains("Provider state must be verified", recovered.LastError, StringComparison.Ordinal);
        Assert.False(await fixture.Store.MarkClaimedOperationCompletedAsync(
            operation.Id,
            beforeRestartOwner,
            restartedAt,
            CancellationToken.None));
        Assert.True(await fixture.Store.MarkClaimedOperationFailedAsync(
            recovered,
            afterRestartOwner,
            "Provider offline",
            restartedAt,
            CancellationToken.None));
        var visible = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.Equal(2, visible.AttemptCount);
        Assert.Equal("Provider offline", visible.LastError);
        Assert.Empty(await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Store_renews_only_an_active_owner_and_rejects_expired_outcomes()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "renew-lease",
                Kind: MessageOperationKind.MarkRead,
                AccountId: "acct-1",
                MessageId: "msg-1",
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: "{}",
                AttemptCount: 0),
            CancellationToken.None);
        var claimedAt = DateTimeOffset.UtcNow;
        Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            "active-owner",
            claimedAt,
            claimedAt.AddSeconds(2),
            CancellationToken.None));

        Assert.False(await fixture.Store.RenewClaimedOperationLeaseAsync(
            operation.Id,
            "different-owner",
            claimedAt.AddSeconds(1),
            claimedAt.AddSeconds(10),
            CancellationToken.None));
        Assert.True(await fixture.Store.RenewClaimedOperationLeaseAsync(
            operation.Id,
            "active-owner",
            claimedAt.AddSeconds(1),
            claimedAt.AddSeconds(10),
            CancellationToken.None));
        Assert.True(await fixture.Store.MarkClaimedOperationCompletedAsync(
            operation.Id,
            "active-owner",
            claimedAt.AddSeconds(5),
            CancellationToken.None));

        var expired = await fixture.EnqueueAdmittedOperationAsync(
            operation with { Id = "expired-owner", CreatedAt = claimedAt.AddSeconds(10) },
            CancellationToken.None);
        Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            "expired-owner",
            claimedAt.AddSeconds(10),
            claimedAt.AddSeconds(11),
            CancellationToken.None));
        Assert.False(await fixture.Store.RenewClaimedOperationLeaseAsync(
            expired.Id,
            "expired-owner",
            claimedAt.AddSeconds(12),
            claimedAt.AddSeconds(20),
            CancellationToken.None));
        Assert.False(await fixture.Store.MarkClaimedOperationCompletedAsync(
            expired.Id,
            "expired-owner",
            claimedAt.AddSeconds(12),
            CancellationToken.None));
        Assert.False(await fixture.Store.MarkClaimedOperationFailedAsync(
            expired,
            "expired-owner",
            "Late failure",
            claimedAt.AddSeconds(12),
            CancellationToken.None));
    }

    [Fact]
    public async Task Store_quarantines_expired_send_instead_of_replaying_an_uncertain_outcome()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "uncertain-send",
                Kind: MessageOperationKind.Send,
                AccountId: "acct-1",
                MessageId: null,
                CreatedAt: now.AddMinutes(-2),
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Send,
                    new SendMailRequest("reader@example.com", ["to@example.com"], [], [], "Subject", "Body", null, [])),
                AttemptCount: 0),
            CancellationToken.None);
        Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            "imap-smtp:acct-1:1001:33333333333333333333333333333333",
            now.AddMinutes(-1),
            now.AddSeconds(-1),
            CancellationToken.None));

        Assert.Empty(await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            "imap-smtp:acct-1:1002:44444444444444444444444444444444",
            now,
            now.AddMinutes(5),
            CancellationToken.None));
        var review = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.Equal(operation.Id, review.Id);
        Assert.True(review.RequiresReview);
        Assert.Equal(now.AddMinutes(-1), review.LastAttemptAt);
        Assert.Null(review.ReplayLeaseExpiresAt);
        Assert.Contains("Review Sent or Drafts", review.LastError, StringComparison.Ordinal);

        Assert.False(await fixture.Store.MarkOperationReconciledAsync(
            operation.Id,
            now,
            CancellationToken.None));
        Assert.True(await fixture.Store.CancelOperationAsync(
            operation.Id,
            now,
            CancellationToken.None));
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Store_retries_uncertain_send_only_after_explicit_review_request()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "reviewed-send-retry",
                Kind: MessageOperationKind.Send,
                AccountId: "acct-1",
                MessageId: null,
                CreatedAt: now.AddMinutes(-2),
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Send,
                    new SendMailRequest("reader@example.com", ["to@example.com"], [], [], "Subject", "Body", null, [])),
                AttemptCount: 0),
            CancellationToken.None);
        Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            "imap-smtp:acct-1:1001:55555555555555555555555555555555",
            now.AddMinutes(-1),
            now.AddSeconds(-1),
            CancellationToken.None));
        Assert.Single(await fixture.Store.ListReviewRequiredOperationsAsync(
            "acct-1",
            10,
            CancellationToken.None));
        var summary = Assert.Single(await fixture.Store.ListQueuedOperationSummariesAsync(10, CancellationToken.None));

        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Store.RetryOperationAfterReviewAsync(
            operation.Id,
            now,
            CancellationToken.None));
        Assert.True(await fixture.Store.RetryOperationAfterUserReviewAsync(
            new ReviewedOperationRetryDecision(
                summary.Id,
                summary.AccountId,
                summary.Kind,
                summary.ReviewGeneration,
                summary.MessageId,
                summary.AttemptCount,
                summary.LastAttemptAt,
                summary.LastError,
                summary.ErrorWasTruncated,
                now),
            CancellationToken.None));
        var retry = Assert.Single(await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None));
        Assert.Equal(operation.Id, retry.Id);
        Assert.False(retry.RequiresReview);
        Assert.Null(retry.LastError);
        Assert.Equal(now, retry.AvailableAt);
    }

    [Fact]
    public async Task Store_persists_remote_conflict_as_terminal_dismissible_queue_state()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "remote-message-conflict",
                Kind: MessageOperationKind.MarkRead,
                AccountId: "acct-1",
                MessageId: "msg-1",
                CreatedAt: now.AddMinutes(-2),
                SerializedPayload: "{}",
                AttemptCount: 0),
            CancellationToken.None);
        Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            "acct-1",
            1,
            "conflict-owner",
            now,
            now.AddMinutes(5),
            CancellationToken.None));

        Assert.True(await fixture.Store.MarkClaimedOperationConflictAsync(
            operation.Id,
            "conflict-owner",
            "The mail service no longer has this message.",
            now.AddSeconds(1),
            CancellationToken.None));
        var conflict = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.True(conflict.HasConflict);
        Assert.False(conflict.RequiresReview);
        Assert.Null(conflict.AvailableAt);
        Assert.Null(conflict.ReplayLeaseExpiresAt);
        Assert.Empty(await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None));
        Assert.Empty(await fixture.Store.ListReviewRequiredOperationsAsync("acct-1", 10, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Store.RetryOperationAfterReviewAsync(
            operation.Id,
            now.AddMinutes(1),
            CancellationToken.None));
        Assert.False(await fixture.Store.RetryOperationAfterUserReviewAsync(
            new ReviewedOperationRetryDecision(
                operation.Id,
                "acct-1",
                MessageOperationKind.MarkRead,
                1,
                "msg-1",
                0,
                conflict.LastAttemptAt,
                conflict.LastError,
                false,
                now.AddMinutes(1)),
            CancellationToken.None));

        Assert.True(await fixture.Store.CancelOperationAsync(operation.Id, now.AddMinutes(1), CancellationToken.None));
        Assert.False(await fixture.Store.CancelOperationAsync(operation.Id, now.AddMinutes(1), CancellationToken.None));
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Account_local_summary_counts_only_active_queue_work()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertMessageSummariesAsync(
            [TestMessage("msg-1", "Subject", "Preview", DateTimeOffset.UtcNow, "provider-msg-1")],
            CancellationToken.None);
        var operation = await fixture.EnqueueAdmittedOperationAsync(
            new QueuedMailOperation(
                Id: "summary-active-operation",
                Kind: MessageOperationKind.MarkRead,
                AccountId: "acct-1",
                MessageId: "msg-1",
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: "{}",
                AttemptCount: 0),
            CancellationToken.None);

        Assert.Equal(
            1,
            (await fixture.Store.GetAccountLocalDataSummaryAsync("acct-1", CancellationToken.None)).PendingOperationCount);

        await fixture.Store.MarkOperationCompletedAsync(
            operation.Id,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(
            0,
            (await fixture.Store.GetAccountLocalDataSummaryAsync("acct-1", CancellationToken.None)).PendingOperationCount);
    }

    [Fact]
    public async Task Store_persists_sync_checkpoints()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();

        var updatedAt = DateTimeOffset.UtcNow;
        await fixture.Store.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                AccountId: "acct-1",
                FolderId: "folder-inbox",
                ProviderState: "uidvalidity=42;uidnext=100",
                UpdatedAt: updatedAt),
            CancellationToken.None);

        var health = await fixture.Store.CheckHealthAsync(CancellationToken.None);
        var checkpoint = await fixture.Store.ReadSyncCheckpointAsync("acct-1", "folder-inbox", CancellationToken.None);
        var missing = await fixture.Store.ReadSyncCheckpointAsync("acct-1", "missing-folder", CancellationToken.None);

        Assert.True(health.DatabaseAvailable);
        Assert.NotNull(checkpoint);
        Assert.Equal("acct-1", checkpoint.AccountId);
        Assert.Equal("folder-inbox", checkpoint.FolderId);
        Assert.Equal("uidvalidity=42;uidnext=100", checkpoint.ProviderState);
        Assert.Equal(updatedAt.ToUnixTimeSeconds(), checkpoint.UpdatedAt.ToUnixTimeSeconds());
        Assert.Null(missing);
    }

    [Fact]
    public async Task Store_persists_provider_labels_and_searches_by_label()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();

        var summary = TestMessage(
            id: "msg/labeled",
            subject: "Travel confirmation",
            bodyPreview: "Flight and hotel details",
            date: DateTimeOffset.Parse("2026-05-22T11:00:00Z"));
        await fixture.Store.UpsertMessageSummariesAsync([summary], CancellationToken.None);
        await fixture.Store.UpsertLabelsAsync(
            [new MailLabel("label-travel", "acct-1", "Travel", "#2563eb", "ProviderTravel")],
            CancellationToken.None);
        await fixture.Store.UpsertMessageLabelsAsync(
            summary.Id,
            ["label-travel"],
            CancellationToken.None);

        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: string.Empty,
                AccountIds: ["acct-1"],
                FolderId: null,
                LabelId: "label-travel",
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal(1, search.Total);
        Assert.Equal(summary.Id, search.Items.Single().Id);

        var labels = await fixture.Store.ListMessageLabelsAsync(summary.Id, CancellationToken.None);
        var label = Assert.Single(labels);
        Assert.Equal("Travel", label.Name);
        Assert.Equal("ProviderTravel", label.ProviderPath);
    }

    [Fact]
    public async Task Store_persists_contacts_calendar_events_and_contact_cards()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        var summary = TestMessage(
            id: "msg/contact",
            subject: "Planning",
            bodyPreview: "Calendar planning",
            date: DateTimeOffset.Parse("2026-05-22T12:00:00Z")) with
        {
            From = "maya@example.com"
        };

        await fixture.Store.UpsertMessageSummariesAsync([summary], CancellationToken.None);
        await fixture.Store.UpsertContactsAsync(
            [new Contact("contact-maya", "Maya Chen", ["maya@example.com"], "Board Office", "Prefers async prep.", true, "people/maya")],
            CancellationToken.None);
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "event-1",
                    "uid-1",
                    "Planning review",
                    DateTimeOffset.Parse("2026-05-23T09:00:00Z"),
                    DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
                    "Video",
                    "maya@example.com",
                    ["reader@example.com"],
                    "FREQ=WEEKLY;COUNT=3",
                    15,
                    "America/New_York",
                    "Tentative",
                    ReminderOffsetsMinutesBefore: [15, 60])
            ],
            CancellationToken.None);

        var contacts = await fixture.Store.ListContactsAsync(
            new ContactQuery("maya", 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var organizationMatches = await fixture.Store.ListContactsAsync(
            new ContactQuery("Board Office", 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var providerIdMatches = await fixture.Store.ListContactsAsync(
            new ContactQuery("people/maya", 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var card = await fixture.Store.GetContactCardAsync("maya@example.com", CancellationToken.None);
        var events = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(
                DateTimeOffset.Parse("2026-05-23T00:00:00Z"),
                DateTimeOffset.Parse("2026-05-24T00:00:00Z"),
                "planning"),
            new PageRequest(0, 10),
            CancellationToken.None);

        var contact = Assert.Single(contacts.Items);
        Assert.Equal("Board Office", contact.Organization);
        Assert.Equal("Prefers async prep.", contact.Notes);
        Assert.True(contact.IsFavorite);
        Assert.Equal("people/maya", contact.ExternalUid);
        Assert.Single(organizationMatches.Items);
        Assert.Single(providerIdMatches.Items);
        Assert.NotNull(card);
        Assert.Equal("Board Office", card.Contact.Organization);
        Assert.Equal("Prefers async prep.", card.Contact.Notes);
        Assert.True(card.Contact.IsFavorite);
        Assert.Equal("people/maya", card.Contact.ExternalUid);
        Assert.Equal(1, card.RelatedMessageCount);
        var calendarEvent = Assert.Single(events.Items);
        Assert.Equal("FREQ=WEEKLY;COUNT=3", calendarEvent.RecurrenceRule);
        Assert.Equal(15, calendarEvent.ReminderMinutesBefore);
        Assert.Equal([15, 60], calendarEvent.ReminderOffsetsMinutesBefore);
        Assert.Equal("America/New_York", calendarEvent.TimeZoneId);
        Assert.Equal("Tentative", calendarEvent.AvailabilityStatus);
        var eventIdMatches = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "event-1"),
            new PageRequest(0, 10),
            CancellationToken.None);
        var externalUidMatches = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "uid-1"),
            new PageRequest(0, 10),
            CancellationToken.None);
        Assert.Contains(eventIdMatches.Items, item => item.Id == "event-1");
        Assert.Contains(externalUidMatches.Items, item => item.ExternalUid == "uid-1");

        var originalExceptionStart = DateTimeOffset.Parse("2026-05-30T09:00:00Z");
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "event-1-exception",
                    "uid-1",
                    "Planning review moved",
                    DateTimeOffset.Parse("2026-05-30T11:00:00Z"),
                    DateTimeOffset.Parse("2026-05-30T12:00:00Z"),
                    "Board room",
                    "maya@example.com",
                    ["reader@example.com"],
                    null,
                    20,
                    "America/New_York",
                    "Free",
                    "event-1",
                    originalExceptionStart,
                    "Edited"),
                new CalendarEvent(
                    "event-1-cancelled",
                    "uid-1",
                    "Planning review cancelled occurrence",
                    DateTimeOffset.Parse("2026-06-06T09:00:00Z"),
                    DateTimeOffset.Parse("2026-06-06T10:00:00Z"),
                    "Video",
                    "maya@example.com",
                    ["reader@example.com"],
                    null,
                    null,
                    "America/New_York",
                    "Tentative",
                    "event-1",
                    DateTimeOffset.Parse("2026-06-06T09:00:00Z"),
                    "Cancelled")
            ],
            CancellationToken.None);

        var exceptionEvents = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(
                DateTimeOffset.Parse("2026-05-30T00:00:00Z"),
                DateTimeOffset.Parse("2026-05-31T00:00:00Z"),
                "moved"),
            new PageRequest(0, 10),
            CancellationToken.None);
        var exceptionEvent = Assert.Single(exceptionEvents.Items);
        Assert.Equal("event-1", exceptionEvent.RecurrenceParentId);
        Assert.Equal(originalExceptionStart, exceptionEvent.RecurrenceOriginalStartsAt);
        Assert.Equal("Edited", exceptionEvent.RecurrenceExceptionKind);

        var cancelledEvents = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "cancelled occurrence"),
            new PageRequest(0, 10),
            CancellationToken.None);
        var cancelledEvent = Assert.Single(cancelledEvents.Items);
        Assert.Equal("event-1", cancelledEvent.RecurrenceParentId);
        Assert.Equal("Cancelled", cancelledEvent.RecurrenceExceptionKind);

        await fixture.Store.DeleteCalendarEventAsync("event-1", CancellationToken.None);
        var afterSeriesDelete = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "Planning review"),
            new PageRequest(0, 10),
            CancellationToken.None);
        Assert.Empty(afterSeriesDelete.Items);
    }

    [Fact]
    public async Task Store_persists_pim_source_accounts_and_deletes_only_explicitly_owned_rows()
    {
        using var fixture = StoreFixture.Create(encryptAtRest: false);
        await fixture.SeedAccountAsync();
        await fixture.Store.UpsertAccountAsync(
            new MailAccount("acct-2", "Second", "second@example.com", MailProviderKind.Gmail, true),
            CancellationToken.None);
        await fixture.Store.UpsertContactsAsync(
            [
                new Contact("contact-acct-1", "First Provider", ["first@example.com"], SourceAccountId: "acct-1"),
                new Contact("contact-acct-2", "Second Provider", ["second@example.com"], SourceAccountId: "acct-2"),
                new Contact("contact-local", "Local Contact", ["local@example.com"])
            ],
            CancellationToken.None);
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                OwnedCalendarEvent("event-acct-1", "First provider event", "acct-1"),
                OwnedCalendarEvent("event-acct-2", "Second provider event", "acct-2"),
                OwnedCalendarEvent("event-local", "Local event", null)
            ],
            CancellationToken.None);

        var summary = await fixture.Store.GetAccountLocalDataSummaryAsync("acct-1", CancellationToken.None);
        var firstContact = Assert.Single((await fixture.Store.ListContactsAsync(
            new ContactQuery("First Provider", 10),
            new PageRequest(0, 10),
            CancellationToken.None)).Items);
        var firstEvent = Assert.Single((await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "First provider event"),
            new PageRequest(0, 10),
            CancellationToken.None)).Items);

        Assert.Equal(1, summary.ContactCount);
        Assert.Equal(1, summary.CalendarEventCount);
        Assert.Equal("acct-1", firstContact.SourceAccountId);
        Assert.Equal("acct-1", firstEvent.SourceAccountId);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.Store.DeleteAccountPersonalInformationAsync("acct-1", CancellationToken.None));
        var policy1 = (await fixture.Store.ReadAccountSpecialFolderPolicyAsync("acct-1", CancellationToken.None))!;
        var op1 = Guid.NewGuid();
        await fixture.Store.BeginAccountRemovalSqlIntentAsync(
            new AccountRemovalSqlIntentStart("acct-1", op1, policy1.LocalGeneration, AccountRemovalSqlMode.KeepLocalArchive),
            CancellationToken.None);
        await fixture.Store.AdvanceAccountRemovalSqlIntentAsync("acct-1", op1, policy1.LocalGeneration, CancellationToken.None);
        var pimDeletion = await fixture.Store.DeleteAccountPersonalInformationForIntentAsync(
            "acct-1", op1, policy1.LocalGeneration, CancellationToken.None);
        var remainingContacts = await fixture.Store.ListContactsAsync(
            new ContactQuery(string.Empty, 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var remainingEvents = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, null),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal(1, pimDeletion.DeletedContactCount);
        Assert.Equal(1, pimDeletion.DeletedCalendarEventCount);
        Assert.Equal(2, remainingContacts.Total);
        Assert.Contains(remainingContacts.Items, contact => contact.Id == "contact-acct-2");
        Assert.Contains(remainingContacts.Items, contact => contact.Id == "contact-local" && contact.SourceAccountId is null);
        Assert.Equal(2, remainingEvents.Total);
        Assert.Contains(remainingEvents.Items, calendarEvent => calendarEvent.Id == "event-acct-2");
        Assert.Contains(remainingEvents.Items, calendarEvent => calendarEvent.Id == "event-local" && calendarEvent.SourceAccountId is null);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.Store.DeleteAccountLocalDataAsync("acct-2", CancellationToken.None));
        var policy2 = (await fixture.Store.ReadAccountSpecialFolderPolicyAsync("acct-2", CancellationToken.None))!;
        var op2 = Guid.NewGuid();
        await fixture.Store.BeginAccountRemovalSqlIntentAsync(
            new AccountRemovalSqlIntentStart("acct-2", op2, policy2.LocalGeneration, AccountRemovalSqlMode.DeleteLocalData),
            CancellationToken.None);
        await fixture.Store.AdvanceAccountRemovalSqlIntentAsync("acct-2", op2, policy2.LocalGeneration, CancellationToken.None);
        var pimDeletion2 = await fixture.Store.DeleteAccountPersonalInformationForIntentAsync(
            "acct-2", op2, policy2.LocalGeneration, CancellationToken.None);
        var accountDeletion = await fixture.Store.DeleteAccountLocalDataForIntentAsync(
            "acct-2", op2, policy2.LocalGeneration, CancellationToken.None);
        var finalContacts = await fixture.Store.ListContactsAsync(
            new ContactQuery(string.Empty, 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var finalEvents = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, null),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal(1, pimDeletion2.DeletedContactCount);
        Assert.Equal(1, pimDeletion2.DeletedCalendarEventCount);
        Assert.Equal(0, accountDeletion.DeletedContactCount);
        Assert.Equal(0, accountDeletion.DeletedCalendarEventCount);
        Assert.Equal("contact-local", Assert.Single(finalContacts.Items).Id);
        Assert.Equal("event-local", Assert.Single(finalEvents.Items).Id);
    }

    [Fact]
    public void VCard_parser_preserves_organization_and_notes()
    {
        var contacts = VCardContactParser.Parse("""
            BEGIN:VCARD
            VERSION:3.0
            UID:contact-maya
            FN:Maya Chen
            ORG:Board Office;Strategy
            NOTE:Prefers concise pre-read packets\nNo long email threads
            EMAIL;TYPE=WORK:maya@example.com
            END:VCARD
            """);

        var contact = Assert.Single(contacts);
        Assert.Equal("contact-maya", contact.Id);
        Assert.Equal("Maya Chen", contact.DisplayName);
        Assert.Equal("Board Office / Strategy", contact.Organization);
        Assert.Equal("Prefers concise pre-read packets No long email threads", contact.Notes);
        Assert.Contains("maya@example.com", contact.EmailAddresses);
    }

    [Theory]
    [InlineData("../secret.txt", "secret.txt")]
    [InlineData("report?.pdf", "report_.pdf")]
    [InlineData("  .  ", "attachment")]
    public void Attachment_file_names_are_sanitized(string input, string expected)
    {
        Assert.Equal(expected, AttachmentBlobStore.SafeFileName(input));
    }

    private static CalendarEvent OwnedCalendarEvent(string id, string summary, string? sourceAccountId) =>
        new(
            id,
            ExternalUid: $"provider-{id}",
            Summary: summary,
            StartsAt: DateTimeOffset.Parse("2026-07-13T09:00:00Z"),
            EndsAt: DateTimeOffset.Parse("2026-07-13T10:00:00Z"),
            Location: null,
            OrganizerEmail: "organizer@example.com",
            AttendeeEmails: [],
            SourceAccountId: sourceAccountId);

    private static MailMessageSummary TestMessage(
        string id,
        string subject,
        string bodyPreview,
        DateTimeOffset date,
        string? providerMessageId = null) =>
        new(
            Id: id,
            AccountId: "acct-1",
            FolderId: "folder-inbox",
            From: "sender@example.com",
            To: ["reader@example.com"],
            Cc: [],
            Subject: subject,
            BodyPreview: bodyPreview,
            Date: date,
            IsRead: false,
            IsFlagged: false,
            HasAttachments: false,
            ThreadId: "thread-1",
            ProviderMessageId: providerMessageId);

    private sealed class StoreFixture : IDisposable
    {
        private const string TestIncarnationId = "11111111111111111111111111111111";
        private readonly FakeQueueIssuer queueIssuer;

        private StoreFixture(string root, SqliteLocalMailStore store, InMemorySecretStore secretStore, FakeQueueIssuer queueIssuer)
        {
            Root = root;
            Store = store;
            SecretStore = secretStore;
            this.queueIssuer = queueIssuer;
        }

        public string Root { get; }

        public SqliteLocalMailStore Store { get; }

        public string DatabasePath => Path.Combine(Root, "tapal.db");

        public string BlobRoot => Path.Combine(Root, "blobs");

        public InMemorySecretStore SecretStore { get; }

        public static StoreFixture Create(bool encryptAtRest)
        {
            var root = Directory.CreateTempSubdirectory("tapal-store-tests-").FullName;
            var secretStore = new InMemorySecretStore();
            var options = new TapalStoreOptions(
                DatabasePath: Path.Combine(root, "tapal.db"),
                BlobRoot: Path.Combine(root, "blobs"),
                EncryptAtRest: encryptAtRest,
                EnableFullTextSearch: true);
            var store = new SqliteLocalMailStore(options, secretStore);
            var issuer = new FakeQueueIssuer(store);
            store.BindQueueCreationIdentityIssuer(issuer, store.AccountWriter);
            return new StoreFixture(root, store, secretStore, issuer);
        }

        public async Task SeedAccountAsync()
        {
            await Store.UpsertAccountAsync(
                new MailAccount("acct-1", "Personal", "reader@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = TestIncarnationId
                },
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-inbox", "acct-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                ],
                CancellationToken.None);
        }

        public async Task<QueuedMailOperation> EnqueueAdmittedOperationAsync(
            QueuedMailOperation operation,
            CancellationToken cancellationToken)
        {
            var selection = await queueIssuer.CaptureCurrentSelectionAsync(operation.AccountId, cancellationToken);
            await using var admission = await queueIssuer.AcquireSameSelectedAdmissionAsync(selection, cancellationToken);
            return await Store.EnqueueOperationAsync(
                operation with { CreationIdentity = admission.Identity },
                admission,
                cancellationToken);
        }

        private sealed class FakeQueueIssuer(SqliteLocalMailStore store) : IRetainedQueueCreationIdentityIssuer
        {
            private async Task<QueueCreationIdentity> BuildIdentityAsync(string accountId, CancellationToken ct)
            {
                var account = (await store.ListAccountsAsync(ct)).First(item => item.Id == accountId);
                return account.ProviderKind switch
                {
                    MailProviderKind.Gmail => new(accountId, account.AccountIncarnationId ?? TestIncarnationId,
                        MailProviderKind.Gmail, account.PrimaryAddress, "https://accounts.google.com", "sub-1"),
                    _ => new(accountId, account.AccountIncarnationId ?? TestIncarnationId,
                        MailProviderKind.ImapSmtp, account.PrimaryAddress,
                        ImapWriterGeneration: "22222222222222222222222222222222",
                        ImapAuthorityDigest: new string('a', 64))
                };
            }

            public Task<QueueCreationIdentity> CaptureCurrentAsync(string accountId, CancellationToken cancellationToken) =>
                BuildIdentityAsync(accountId, cancellationToken);

            public Task RequireSameCurrentAsync(QueueCreationIdentity expected, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public async Task<IQueueCreationIdentitySelection> CaptureCurrentSelectionAsync(string accountId, CancellationToken cancellationToken) =>
                new Selection(await BuildIdentityAsync(accountId, cancellationToken));

            public Task<IQueueCreationIdentityAdmission> AcquireSameSelectedAdmissionAsync(
                IQueueCreationIdentitySelection selection, CancellationToken cancellationToken) =>
                Task.FromResult<IQueueCreationIdentityAdmission>(new Admission(selection.Identity));

            public Task<IQueueCreationIdentityAdmission> AcquireSameCurrentAdmissionAsync(
                QueueCreationIdentity expected, string selectedSecretName, string? selectedWriterGeneration, CancellationToken cancellationToken) =>
                Task.FromResult<IQueueCreationIdentityAdmission>(new Admission(expected));

            public IDisposable RetainOperation(IQueueCreationIdentityAdmission admission, string accountId) => new NoopDisposable();

            public async Task<IDraftPublicationCreationSelection> CaptureNewDraftSelectionAsync(string accountId, CancellationToken cancellationToken) =>
                new DraftSelection(await BuildIdentityAsync(accountId, cancellationToken), $"draft-{Guid.NewGuid():N}", $"draft-{Guid.NewGuid():N}");

            public Task<IDraftPublicationCreationAdmission> AcquireSameDraftAdmissionAsync(
                IDraftPublicationCreationSelection selection, CancellationToken cancellationToken) =>
                Task.FromResult<IDraftPublicationCreationAdmission>(new DraftAdmission(selection.Identity, selection.OperationId, selection.MessageId));

            public IDisposable RetainDraftOperation(
                IDraftPublicationCreationAdmission admission, string accountId, string operationId, string messageId) =>
                new NoopDisposable();

            private sealed record Selection(QueueCreationIdentity Identity) : IQueueCreationIdentitySelection;
            private sealed record Admission(QueueCreationIdentity Identity) : IQueueCreationIdentityAdmission
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            private sealed record DraftSelection(QueueCreationIdentity Identity, string OperationId, string MessageId)
                : IDraftPublicationCreationSelection;
            private sealed record DraftAdmission(QueueCreationIdentity Identity, string OperationId, string MessageId)
                : IDraftPublicationCreationAdmission
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            private sealed class NoopDisposable : IDisposable
            {
                public void Dispose() { }
            }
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
    }

    private sealed class FailingReadStream(byte[] prefix) : Stream
    {
        private readonly MemoryStream prefix = new(prefix);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = prefix.Read(buffer, offset, count);
            return read > 0 ? read : throw new IOException("No space left on device");
        }

        public override int Read(Span<byte> buffer)
        {
            var read = prefix.Read(buffer);
            return read > 0 ? read : throw new IOException("No space left on device");
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = prefix.Read(buffer.Span);
            return read > 0
                ? ValueTask.FromResult(read)
                : ValueTask.FromException<int>(new IOException("No space left on device"));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
