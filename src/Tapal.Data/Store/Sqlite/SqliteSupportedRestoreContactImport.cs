// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private async Task ImportSupportedLocalContactAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row, Action requireCurrent, CancellationToken token)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan, row);
        if (!entry.LocalContacts || entry.Quarantine || row.SourceCatalog != exact.Plan.SourceCatalog ||
            row.TableName != "contacts") throw InvalidPeerRestore();
        var charge = ContactRestoreProjection.RequiredReceiverBytes(row);
        if (charge < 0 || charge > entry.ContactReceiverAdmitted - entry.ContactReceiverClaimed) throw InvalidPeerRestore();
        entry.ContactReceiverClaimed = checked(entry.ContactReceiverClaimed + charge);
        // First-pass credit stays retained; this callback never refunds its
        // JSON/model/parameter/readback/mapping destinations on return/failure.
        if (!ContactRestoreProjection.TryCapture(row, token, out var captured) || captured is null) throw InvalidPeerRestore();
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        var targetId = "contact-" + Guid.NewGuid().ToString("N");
        if (targetId == captured.Id) throw InvalidPeerRestore();
        var target = captured with { Id = targetId };
        var written = await InsertContactRowAsync(connection, transaction, target, token).ConfigureAwait(false);
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        if (written.Changed != 1 || await ScalarAsync<long>(connection, """
            SELECT count(*) FROM contacts WHERE id=$id COLLATE BINARY AND display_name=$displayName COLLATE BINARY
                AND email_json=$emailJson COLLATE BINARY AND organization IS $organization COLLATE BINARY
                AND notes IS $notes COLLATE BINARY AND typeof(is_favorite)='integer' AND is_favorite=$favorite
                AND external_uid IS $externalUid COLLATE BINARY AND photo_uri IS NULL AND source_account_id IS NULL
                AND provider_witness_id IS NULL AND provider_witness_account_id IS NULL
                AND provider_witness_incarnation_id IS NULL AND provider_witness_issuer IS NULL
                AND provider_witness_subject IS NULL AND provider_witness_resource_id IS NULL;
            """, token, transaction, ("$id", target.Id), ("$displayName", target.DisplayName),
            ("$emailJson", written.EmailJson), ("$organization", target.Organization), ("$notes", target.Notes),
            ("$favorite", target.IsFavorite ? 1 : 0), ("$externalUid", target.ExternalUid)).ConfigureAwait(false) != 1)
            throw InvalidPeerRestore();
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        // Contacts currently has no contact-owned incarnation/revision. The
        // actual fresh ID is mapped; neither source nor target lifetime is invented.
        await RecordSupportedRestoreTypedMapAsync(connection, transaction, exact, borrowed, row,
            7, captured.Id, null, null, null, false, null, target.Id, null, token).ConfigureAwait(false);
    }
}
