// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Runs inside the FK-ON migration transaction after exact 122 schema
    // qualification and before any snapshot or table swap for 0123.
    private static async Task RequireStopRetentionAndVcardOrigin123MigrationDependenciesAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        if (await ScalarAsync<long>(connection, """
            SELECT
                EXISTS(SELECT 1 FROM sqlite_schema child, pragma_foreign_key_list(child.name, 'main') fk
                    WHERE child.type = 'table' AND fk."table" COLLATE NOCASE = 'provider_content_fetch_tickets')
              OR EXISTS(SELECT 1 FROM sqlite_schema child, pragma_foreign_key_list(child.name, 'main') fk
                    WHERE child.type = 'table'
                      AND child.name COLLATE NOCASE NOT IN (
                          'restore_import_items_v10',
                          'restore_import_quarantine_items_v10',
                          'restore_import_item_observations_v10',
                          'restore_import_typed_identity_maps_v10')
                      AND fk."table" COLLATE NOCASE IN (
                          'restore_import_items_v10',
                          'restore_import_quarantine_items_v10',
                          'restore_import_item_observations_v10',
                          'restore_import_typed_identity_maps_v10'))
              OR EXISTS(SELECT 1 FROM sqlite_schema
                    WHERE type = 'view'
                      AND CASE WHEN typeof(sql) <> 'text' OR length(CAST(sql AS BLOB)) NOT BETWEEN 1 AND 131072
                          THEN 1 ELSE instr(lower(sql), 'provider_content_fetch_tickets') END <> 0)
              OR EXISTS(SELECT 1 FROM sqlite_schema
                    WHERE tbl_name COLLATE NOCASE = 'provider_content_fetch_tickets' AND sql IS NOT NULL
                      AND NOT ((type = 'table' AND name COLLATE BINARY = 'provider_content_fetch_tickets')
                        OR (type = 'index' AND name COLLATE BINARY IN (
                            'ix_provider_fetch_current_target',
                            'ix_provider_fetch_current_message',
                            'ix_provider_fetch_current_folder'))
                        OR (type = 'trigger' AND name COLLATE BINARY IN (
                            'provider_fetch_insert_identity',
                            'provider_fetch_immutable',
                            'provider_fetch_preserve_evidence',
                            'provider_fetch_incarnation_insert',
                            'provider_fetch_incarnation_no_rebind',
                            'pop3_fetch_target_admission',
                            'draft_witness_provider_content_fetch_tickets_insert',
                            'draft_witness_provider_content_fetch_tickets_update',
                            'draft_witness_provider_content_fetch_tickets_delete',
                            'draft_witness_provider_content_fetch_tickets_insert_victim',
                            'draft_witness_provider_content_fetch_tickets_update_victim',
                            'generic_target_provider_content_fetch_tickets_insert',
                            'generic_target_provider_content_fetch_tickets_delete',
                            'generic_target_provider_content_fetch_tickets_update',
                            'generic_target_provider_content_fetch_tickets_insert_victim',
                            'generic_target_provider_content_fetch_tickets_update_victim'))))
              OR (SELECT COUNT(*) FROM sqlite_schema
                    WHERE type = 'trigger' AND name COLLATE BINARY IN (
                        'restored_account_reservation_admit',
                        'provider_stop_ticket_retirement_delete',
                        'provider_stop_operation_retirement_delete',
                        'provider_stop_retired_operation_no_delete',
                        'provider_stop_retired_token_no_delete')) <> 5
              OR EXISTS(SELECT 1 FROM sqlite_schema WHERE name COLLATE NOCASE IN (
                    'tapal_restore_import_items_v10_snapshot123',
                    'tapal_restore_import_quarantine_items_v10_snapshot123',
                    'tapal_restore_import_item_observations_v10_snapshot123',
                    'tapal_restore_import_typed_identity_maps_v10_snapshot123',
                    'tapal_provider_content_fetch_tickets_snapshot123',
                    'local_import_vcard_origin_witnesses',
                    'provider_content_stop_removal_admissions',
                    'provider_content_stop_removal_tombstones',
                    'ix_provider_stop_removal_tombstones_account'))
              OR EXISTS(SELECT 1 FROM sqlite_temp_schema WHERE name COLLATE NOCASE IN (
                    'provider_content_fetch_tickets',
                    'tapal_provider_content_fetch_tickets_snapshot123',
                    'tapal_0123_fetch_assert',
                    'restore_import_items_v10',
                    'restore_import_quarantine_items_v10',
                    'restore_import_item_observations_v10',
                    'restore_import_typed_identity_maps_v10',
                    'tapal_restore_import_items_v10_snapshot123',
                    'tapal_restore_import_quarantine_items_v10_snapshot123',
                    'tapal_restore_import_item_observations_v10_snapshot123',
                    'tapal_restore_import_typed_identity_maps_v10_snapshot123',
                    'local_import_vcard_origin_witnesses',
                    'provider_content_stop_removal_admissions',
                    'provider_content_stop_removal_tombstones',
                    'restored_account_reservations'));
            """, token, transaction).ConfigureAwait(false) != 0)
        {
            throw SelectedMigrationHeld();
        }

        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM sqlite_schema
            WHERE tbl_name COLLATE NOCASE = 'provider_content_fetch_tickets'
              AND type = 'trigger';
            """, token, transaction).ConfigureAwait(false) != 16)
        {
            throw SelectedMigrationHeld();
        }
    }
}
