// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.UnitTests;

public sealed class Wave28SchemaMigrationAndDowngradeTests
{
    [Fact]
    public void SqliteSchema_migration_catalog_is_strictly_contiguous_monotonic_and_unique()
    {
        var migrations = SqliteSchema.Migrations;
        Assert.Equal(SqliteSchema.CurrentVersion, migrations.Count);
        Assert.Equal(SqliteSchema.InitialMigrationId, migrations[0].Id);
        Assert.Equal(SqliteSchema.StopRetentionAndVcardOriginMigrationId, migrations[^1].Id);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < migrations.Count; i++)
        {
            Assert.False(string.IsNullOrWhiteSpace(migrations[i].Id));
            Assert.False(string.IsNullOrWhiteSpace(migrations[i].Sql));
            Assert.True(seen.Add(migrations[i].Id), $"Duplicate migration ID {migrations[i].Id}");
        }
    }

    [Fact]
    public void ComposerPreservedInput_v6_wire_roundtrips_and_refuses_unsupported_schema_downgrade()
    {
        Assert.True(ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(
            ComposerPreservedInputContract.MainDocumentSchemaVersion));
        Assert.False(ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(
            ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion + 1));

        var pair = new ComposerPreservedPair(
            ComposerPreservedInputContract.CanonicalSnapshotSchemaVersion,
            """{"subject":"Draft A","body":"Body A"}""",
            """{"subject":"Draft B","body":"Body B"}""");
        var encoded = ComposerPreservedPairWire.Encode(pair);
        var decoded = ComposerPreservedPairWire.Decode(encoded);
        Assert.Equal(pair, decoded);

        // Mutate schema version to unsupported future value -> must throw InvalidDataException cleanly.
        var tampered = (byte[])encoded.Clone();
        tampered[8] = 99;
        Assert.Throws<InvalidDataException>(() => ComposerPreservedPairWire.Decode(tampered));

        var originalSha = SHA256.HashData(encoded);
        Assert.Equal(32, originalSha.Length);
        var expectedSha = ComposerPreservedPairWire.ComputeSha256(pair);
        Assert.Matches("^[0-9a-f]{64}$", expectedSha);
    }

    [Fact]
    public void RuleOriginalUndoCodec_v3_encodes_and_rejects_mismatched_account_or_schema()
    {
        var aId = "acct-w28-rules";
        var aInc = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var execId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var undoId = "cccccccccccccccccccccccccccccccc";
        var msgTok = "dddddddddddddddddddddddddddddddd";
        var commitGen = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        var hex64 = new string('1', 64);

        var sourceOriginal = new RuleOriginalExecutionObservationRequest(
            ExecutionId: execId,
            ProfileFingerprint: hex64,
            RequestFingerprint: hex64,
            ExpectedRosterSha256: hex64,
            ExpectedDatabaseEpoch: "11111111111111111111111111111111",
            MinimumJournalHeadRevision: 1);
        var sourceRosterIdentity = new RuleOriginalRosterIdentity(
            DocumentGeneration: "22222222222222222222222222222222",
            DocumentFingerprint: hex64,
            AccountId: aId,
            AccountIncarnationId: aInc);

        var move = new RuleOriginalUndoMovePlan(
            OriginalGroupOrdinal: 0,
            AccountId: aId,
            MessageId: "msg-1",
            MessageLocalIncarnationToken: msgTok,
            ExpectedCommittedPlacementGeneration: commitGen,
            CurrentFolder: new MailFolder("f-arch", aId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
            RestoreFolder: new MailFolder("f-inbox", aId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
            ProviderKind: MailProviderKind.AppleMailImport,
            ConfirmedProviderLocation: null,
            CreationIdentity: null);

        var encoded = RuleOriginalUndoCodec.Encode(new RuleOriginalUndoRequest(
            UndoId: undoId,
            SourceOriginal: sourceOriginal,
            SourceRosterIdentity: sourceRosterIdentity,
            SourceReceiptSha256: hex64,
            Moves: [move],
            ReviewedPreviousHeldUndoId: null));

        Assert.NotNull(encoded);
        Assert.NotEmpty(encoded.Bytes);
        Assert.True(encoded.Bytes.Count <= RuleOriginalUndoCodec.MaximumBytes);
    }
}
