// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave28SqliteAndDocumentDowngradeIntegrationTests
{
    [Fact]
    public async Task SchemaRegistry_and_SQLite_refuse_future_downgrade_preserving_original_bytes_and_post_upgrade_data()
    {
        SqliteRuntime.Initialize();
        var root = Path.Combine("/private/tmp", $"tapal-w28-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "mail-future.db");
            var blobDir = Path.Combine(root, "blobs");
            Directory.CreateDirectory(blobDir);

            // Seed a real SQLite database pretending to come from a newer/unsupported future migration.
            await using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString()))
            {
                await seed.OpenAsync();
                await using var cmd = seed.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE schema_migrations(id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);
                    INSERT INTO schema_migrations VALUES('0123_future_post_upgrade_schema', '2026-12-21T00:00:00Z');
                    CREATE TABLE post_upgrade_records(id TEXT PRIMARY KEY NOT NULL, token_ref TEXT NOT NULL);
                    INSERT INTO post_upgrade_records VALUES('rec-1', 'rotated-key-ref-v9');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var originalDbBytes = await File.ReadAllBytesAsync(dbPath);
            var originalSha = SHA256.HashData(originalDbBytes);

            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, blobDir, EncryptAtRest: false, EnableFullTextSearch: true));
            var initFailure = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => store.InitializeAsync(CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Unavailable, initFailure.Kind);

            // Exact original bytes must remain completely untouched after downgrade refusal.
            Assert.Equal(originalSha, SHA256.HashData(await File.ReadAllBytesAsync(dbPath)));

            // Schema registry validates SQLite migration catalog contiguity + JSON compatibility invariants.
            var registry = new TapalSchemaCompatibilityRegistryService();
            var catalogEntries = SqliteSchema.Migrations.Select((m, idx) => (idx + 1, m.Id)).ToList();
            var catResult = registry.ValidateSqliteMigrationCatalogContiguity(catalogEntries);
            Assert.True(catResult.IsValid, catResult.FailureReason);
            Assert.Equal(SqliteSchema.CurrentVersion, catResult.CatalogCount);

            var downgradeDecision = registry.EvaluateCompatibility(
                "sqlite.mailbox",
                SqliteSchema.CurrentVersion + 1,
                hasVerifiedRetainedCopy: true,
                originalBytesIntact: true,
                isPlaintextLegacyFallbackAttempted: false);
            Assert.False(downgradeDecision.IsAdmitted);
            Assert.Equal(SchemaCompatibilityDisposition.DowngradeRefusedPreserveOriginal, downgradeDecision.Disposition);
            Assert.True(downgradeDecision.PreservesOriginalBytes);
            Assert.True(downgradeDecision.PreservesPostUpgradeRecordsAndCredentials);

            var plaintextDecision = registry.EvaluateCompatibility(
                "json.account-settings-backup",
                1,
                hasVerifiedRetainedCopy: true,
                originalBytesIntact: true,
                isPlaintextLegacyFallbackAttempted: true);
            Assert.False(plaintextDecision.IsAdmitted);
            Assert.Equal(SchemaCompatibilityDisposition.LegacyPlaintextFallbackRefused, plaintextDecision.Disposition);

            foreach (var family in registry.CanonicalFamilies)
            {
                var currentDecision = registry.EvaluateCompatibility(
                    family.FamilyId,
                    family.CurrentVersion,
                    hasVerifiedRetainedCopy: true,
                    originalBytesIntact: true,
                    isPlaintextLegacyFallbackAttempted: false);
                Assert.True(currentDecision.IsAdmitted, $"Expected {family.FamilyId} v{family.CurrentVersion} admitted.");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SelectedOriginalEml_enforces_exact_witness_ceiling_no_overwrite_and_loaded_mbox_scope()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w28-eml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var svc = new TapalSelectedOriginalEmlRecoveryService();
            var witness = new SelectedOriginalEmlWitness("acct-1", "msg-42", "tok-0084-a", "raw/msg-42.eml", IsLegacyPlaintext: true);
            var rawEml = "From: a@example.com\r\nTo: b@example.com\r\nSubject: Original\r\n\r\nExact octets"u8.ToArray();
            var outFile = Path.Combine(root, "exported.eml");

            // 1. Mismatched 0084 token or key -> refused without publishing file (zero by-ID fallback).
            var wrongToken = witness with { MessageIncarnationToken0084 = "tok-0084-stale" };
            var refused = await svc.RecoverToPrivateFileAsync(
                wrongToken, witness, new MemoryStream(rawEml), outFile, 1024, CancellationToken.None);
            Assert.False(refused.IsPublished);
            Assert.False(File.Exists(outFile));

            // 2. Exceeds configured ceiling -> refused with zero partial file left behind.
            var overLimit = await svc.RecoverToPrivateFileAsync(
                witness, witness, new MemoryStream(rawEml), outFile, rawEml.Length - 1, CancellationToken.None);
            Assert.False(overLimit.IsPublished);
            Assert.False(File.Exists(outFile));

            // 3. Exact witness -> writes exact bytes with owner-only 0600 permissions & SHA-256 verification.
            var published = await svc.RecoverToPrivateFileAsync(
                witness, witness, new MemoryStream(rawEml), outFile, null, CancellationToken.None);
            Assert.True(published.IsPublished);
            Assert.Equal(rawEml.Length, published.BytesWritten);
            Assert.True(published.PreservedLegacyPlaintextCustody);
            Assert.Equal(rawEml, await File.ReadAllBytesAsync(outFile));
            Assert.DoesNotContain(root, published.RedactedStatus, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(outFile));
            }

            // 4. Existing destination -> refuses overwrite and keeps original bytes intact.
            var existingOverwriteAttempt = await svc.RecoverToPrivateFileAsync(
                witness, witness, new MemoryStream("replacement"u8.ToArray()), outFile, null, CancellationToken.None);
            Assert.False(existingOverwriteAttempt.IsPublished);
            Assert.Equal(rawEml, await File.ReadAllBytesAsync(outFile));

            // 5. Loaded-results MBOX cohort freezes witnesses and refuses full-account export.
            var fullAccountRefused = svc.EvaluateLoadedResultsMboxCohortExport(
                [new LoadedMboxRowWitness("acct-1", "inc-1", "m1", "t1", "k1", IsLoaded: true)],
                requestsFullAccountExport: true);
            Assert.False(fullAccountRefused.IsAdmitted);

            var cohortPlan = svc.EvaluateLoadedResultsMboxCohortExport(
                [
                    new LoadedMboxRowWitness("acct-1", "inc-1", "m1", "t1", "k1", IsLoaded: true),
                    new LoadedMboxRowWitness("acct-1", "inc-1", "m2", "t2", "k2", IsLoaded: false)
                ],
                requestsFullAccountExport: false);
            Assert.True(cohortPlan.IsAdmitted);
            Assert.Equal(1, cohortPlan.FrozenLoadedCount);
            Assert.Equal(1, cohortPlan.UnloadedCount);
            Assert.True(cohortPlan.PreservesLoadedResultsScopeOnly);
            Assert.NotNull(cohortPlan.UnloadedWarning);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task UndoSendWindow_corrupt_or_oversized_file_preserves_original_bytes_and_refuses_silent_reset()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w28-undosend-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var svc = new UndoSendWindowPreferenceService(platform);
            var saved = await svc.SaveAsync(20, CancellationToken.None);
            Assert.Equal(20, saved.Seconds);

            var settingPath = Path.Combine(platform.Paths.ConfigDirectory, "undo-send-window-preferences.json");
            Assert.True(File.Exists(settingPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settingPath));
            }

            // Overwrite with invalid oversized payload -> LoadAsync & SaveAsync fail closed without deleting bytes.
            var oversizedBytes = Encoding.UTF8.GetBytes(new string('x', 8192));
            await File.WriteAllBytesAsync(settingPath, oversizedBytes);
            await Assert.ThrowsAnyAsync<Exception>(() => svc.LoadAsync(CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => svc.SaveAsync(10, CancellationToken.None));
            Assert.Equal(oversizedBytes, await File.ReadAllBytesAsync(settingPath));

            var unfinished = new UndoSendWindowUnfinishedWorkService(platform);
            Assert.NotNull(unfinished.Store);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
