// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Tapal-owned payload/reference credit, not CLR/SQLite heap or GC proof.
    // The target retains one 1187780-byte sink through original full retirement;
    // it never allocates another sink per row. The pinned shared pool's maximum
    // title 2048/body 524288-char buckets are charged for EVERY row: pool Return
    // retains buffers and async continuations need not reuse the same TLS pool.
    // Non-reusable readback/scalar/parameter/wrapper payload is also charged per
    // Journal row before factories. Source model/tapes remain independently
    // charged and clearing locals never regrants this original target capacity.
    internal static long JournalRestoreWorkingCharge(ProfileTransferRestoreInputSession.PeerImportPlan plan)
    {
        // New same-item observation admission and both commit/reconciliation
        // readbacks are charged independently of the old102 manifest actor.
        // Likewise every peer/Journal typed-map write plus exact readback has
        // a cumulative parameter/control/reference allowance. No per-row
        // managed allocation is declared physically freed by its async return.
        var metadata = checked((long)plan.ManifestCount * (16384L + 512L * IntPtr.Size) +
            (long)plan.SqlItemsExpected * (16384L + 512L * IntPtr.Size) +
            plan.ExpectedMappings * (16384L + 512L * IntPtr.Size));
        if (plan.JournalRows == 0) return metadata;
        return checked(metadata +
            (long)JournalFingerprintCapacity(LocalJournalInput.MaximumTitleCharacters, LocalJournalInput.MaximumBodyCharacters) +
            plan.JournalRows * (2L * (2048 + 524288) +
            // Original native readback caps also fund a refusing read: each
            // UTF16 destination has at most its admitted encoded-byte cap.
            2L * (4000 + 128 + 40 + 800 + 262144 + 3 * 256) +
            2048 + 65536 + 4096L * IntPtr.Size));
    }

    private async Task ImportSupportedJournalRowAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row, Action requireCurrent, CancellationToken token)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan, row);
        if (!entry.JournalEntries || entry.Table is not { } table || row.TableName != "journal_entries" ||
            row.SourceCatalog != exact.Plan.SourceCatalog) throw InvalidPeerRestore();
        var policy = ProfileTransferSqlCarrierPolicy.Specification("journal_entries", row.SourceCatalog);
        if (row.SourceSchemaSha256 != policy.SchemaSha256 || row.Fields.Count != policy.Columns.Count ||
            row.SourceRowId.HasValue != table.HasRowId) throw InvalidPeerRestore();
        for (var field = 0; field < row.Fields.Count; field++)
            if (row.Fields[field].Name != policy.Columns[field].Name ||
                row.Fields[field].Value.Disposition != policy.Columns[field].Disposition) throw InvalidPeerRestore();
        string Text(string name, int characters, int utf8Bytes, bool empty = false)
        {
            var text = PeerRestoreText(row, name);
            if (text.Length > characters || !empty && text.Length == 0 ||
                table.Encoding == ProfileLogicalSqlTextEncoding.Utf8 && Encoding.UTF8.GetByteCount(text) > utf8Bytes ||
                (table.Encoding is ProfileLogicalSqlTextEncoding.Utf16LittleEndian or ProfileLogicalSqlTextEncoding.Utf16BigEndian) &&
                    checked(2L * text.Length) > utf8Bytes) throw InvalidPeerRestore();
            return text;
        }
        // Actual TPST native kind/encoded-size admission precedes materializing
        // each model in the original decoder. These additional closed product
        // limits precede this row's factory, fingerprint or parameterized write.
        var originalId = Text("id", LocalJournalInput.MaximumIdentityCharacters, 4000);
        var originalIncarnation = Text("incarnation", 32, 128);
        var originalRevision = PeerRestoreInteger(row, "revision", 0, long.MaxValue);
        var date = JournalDate(Text("local_date", 10, 40));
        var title = Text("title", LocalJournalInput.MaximumTitleCharacters, 800, true);
        var body = Text("body", LocalJournalInput.MaximumBodyCharacters, 262144, true);
        var created = ParseInstant(Text("created_at_utc", 33, 256));
        var updated = ParseInstant(Text("updated_at_utc", 33, 256));
        DateTimeOffset? deleted = PeerRestoreField(row, "deleted_at_utc").Kind == ProfileTransferSqlValueKind.Null
            ? null : ParseInstant(Text("deleted_at_utc", 33, 256));
        var originalOperation = Text("creation_operation_id", 32, 128);
        var originalFingerprint = Text("creation_fingerprint", 64, 256);
        LocalJournalInput.Hex(originalOperation);
        if (originalId != "journal-" + originalOperation || !IsLowerHex(originalFingerprint, 64)) throw InvalidPeerRestore();
        _ = CaptureStoredJournalEntry(originalId, originalIncarnation, originalRevision, date, title, body, created, updated, deleted);
        var draft = LocalJournalInput.Capture(new JournalEntryDraft(date, title, body));
        var operation = NewPeerIdentity(); var incarnation = NewPeerIdentity();
        var fingerprint = exact.Target.JournalFingerprint(this, draft);
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        var current = await CreateJournalRowInTransactionAsync(connection, transaction, exact.TargetEpoch,
            operation, incarnation, draft, created, updated, deleted, fingerprint, token).ConfigureAwait(false);
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        if (current.Version.DatabaseEpoch != exact.TargetEpoch || current.Version.EntryId != "journal-" + operation ||
            current.Version.Incarnation != incarnation || current.Version.Revision != 0 || current.Links.Count != 0 ||
            current.Entry.LocalDate != date || current.Entry.Title != title || current.Entry.Body != body ||
            current.Entry.CreatedAtUtc != created || current.Entry.UpdatedAtUtc != updated || current.Entry.DeletedAtUtc != deleted)
            throw InvalidPeerRestore();
        await RecordSupportedRestoreTypedMapAsync(connection, transaction, exact, borrowed, row,
            5, originalId, originalIncarnation, originalRevision, null, deleted is not null,
            null, current.Version.EntryId, incarnation, token).ConfigureAwait(false);
    }
}
