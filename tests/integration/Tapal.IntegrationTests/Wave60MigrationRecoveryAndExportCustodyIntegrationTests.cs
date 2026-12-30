// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class Wave60MigrationRecoveryAndExportCustodyIntegrationTests
{
    static Wave60MigrationRecoveryAndExportCustodyIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }
    [Fact]
    public async Task PrivateConfigRoot_atomic_reservation_external_journal_head_SqliteWalSnapshot_and_PickerStream_integrate()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w60-int-");
        try
        {
            // 1. Real filesystem empty-parent public-export reservation + external anti-rollback journal head.
            var exportParent = Path.Combine(tempRoot.FullName, "public-export-stage");
            var journalDir = Path.Combine(tempRoot.FullName, "external-journal-anchor");
            Directory.CreateDirectory(exportParent);
            Directory.CreateDirectory(journalDir);

            var adoption = new TapalFrameworkWave30AdoptionService();
            var commitHex = new string('f', 64);

            // Fail-closed: placing journal head inside writable exportParent is refused.
            var insideParentAttempt = adoption.ReservePublicExportParentAndAnchorJournal(
                exportParent,
                Path.Combine(exportParent, "head.txt"),
                previousExternalSequence: 10,
                proposedSequence: 11,
                commitHex);
            Assert.False(insideParentAttempt.Admitted);
            Assert.Equal("journal_head_must_live_outside_writable_export_parent", insideParentAttempt.RefusalCode);

            // Valid reservation outside writable export parent creates exclusive lock + anchor.
            var externalAnchor = Path.Combine(journalDir, "head.txt");
            var okPlan = adoption.ReservePublicExportParentAndAnchorJournal(
                exportParent,
                externalAnchor,
                previousExternalSequence: 10,
                proposedSequence: 11,
                commitHex);
            Assert.True(okPlan.Admitted);
            Assert.True(okPlan.ExclusiveEmptyReservationCreated);
            Assert.True(File.Exists(Path.Combine(exportParent, ".tapal-public-export-reservation.lock")));
            Assert.StartsWith("11:", await File.ReadAllTextAsync(externalAnchor), StringComparison.Ordinal);

            // Non-empty exportParent refuses replay or duplicate phase-0 reservation.
            var replayRefused = adoption.ReservePublicExportParentAndAnchorJournal(
                exportParent,
                externalAnchor,
                previousExternalSequence: 11,
                proposedSequence: 12,
                commitHex);
            Assert.False(replayRefused.Admitted);
            Assert.Equal("export_parent_must_be_empty_before_reservation", replayRefused.RefusalCode);

            // 2. Real SQLite read-only Thunderbird address-book WAL snapshot check + PickerStream null path.
            var abookDbPath = Path.Combine(tempRoot.FullName, "abook.sqlite");
            await using (var initConn = new SqliteConnection($"Data Source={abookDbPath};Mode=ReadWriteCreate;Pooling=False"))
            {
                await initConn.OpenAsync();
                await using var cmd = initConn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE ab_cards (uid TEXT PRIMARY KEY, email TEXT); INSERT INTO ab_cards VALUES ('c1', 'a@example.org'); PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteNonQueryAsync();
            }

            string? observedEmail;
            await using (var roConn = new SqliteConnection($"Data Source={abookDbPath};Mode=ReadOnly;Pooling=False"))
            {
                await roConn.OpenAsync();
                await using var cmd = roConn.CreateCommand();
                cmd.CommandText = "SELECT email FROM ab_cards WHERE uid='c1';";
                observedEmail = (string?)await cmd.ExecuteScalarAsync();
            }

            var providerSvc = new MailProviderPimAndQueueCustodyService();
            var abResult = providerSvc.ValidateThunderbirdRootAndSqliteAddressBook(
                tempRoot.FullName,
                tempRoot.FullName,
                "thunderbird.local",
                "thunderbird.local",
                "retained-tb-obj-1",
                walReadOnlySnapshotClean: observedEmail == "a@example.org",
                writableLockHeldElsewhere: false);
            Assert.True(abResult.Admitted);
            Assert.True(abResult.ReadOnlyAddressBookWalAdmitted);

            var picker = providerSvc.IssuePickerStreamProvenance("run-picker-w60", "archive.mbx", 4096, new string('d', 64));
            Assert.Null(picker.PrivateFilePath);
            Assert.True(picker.PreservesPolicyForeignKeys);

            // 3. Framework FormRecoverySavedHistoryResumeHelper round-trip via Wave 30 service.
            var resume = adoption.ResumeAndAppendReminderDefaultsDraft(
                "Call supplier at 10:00",
                ["Inherited note 1", "Inherited note 2"],
                "Updated note 3");
            Assert.True(resume.Succeeded);
            Assert.Equal("Updated note 3", resume.CurrentDraftDescription);
            Assert.Equal(2, resume.InheritedHistoryCount);
            Assert.Equal(1, resume.LocalAcknowledgedCount);
            Assert.Equal(3, resume.NextSubmissionVersion);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }
}
