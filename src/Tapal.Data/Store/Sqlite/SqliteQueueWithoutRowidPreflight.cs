using System.Data;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

// Read-only inventory for the proposed 0080 rebuild. This is deliberately not
// migration admission: SQL-definition fingerprints, recovery-space evidence and
// an owned WAL-consistent recovery point have not been implemented yet.
internal static class SqliteQueueWithoutRowidPreflight
{
    private const int ReviewedInstalledMigrationCount = 94;
    private const int MaximumSchemaObjects = 4096;
    private const string SchemaObjectLimitFinding = "The live schema exceeds the bounded inventory limit.";
    private const int MaximumDefinitionBytes = 262144;
    private const int MaximumIdentifierBytes = 1024;
    private const int MaximumTypeBytes = 32;

    private static readonly HashSet<string> QueueTriggers = new(StringComparer.Ordinal)
    {
        "draft_cancel_queue_insert", "draft_cancel_queue_update_identity",
        "draft_witness_operation_queue_insert", "draft_witness_operation_queue_update",
        "draft_witness_operation_queue_delete", "draft_witness_operation_queue_insert_victim",
        "draft_witness_operation_queue_update_victim",
        "generic_target_operation_queue_insert", "generic_target_operation_queue_delete",
        "generic_target_operation_queue_update", "generic_target_operation_queue_insert_victim",
        "generic_target_operation_queue_update_victim",
        "imap_separated_queue_insert", "imap_separated_queue_update",
        "legacy_sample_queue_insert_hold", "legacy_sample_queue_update_hold",
        "legacy_sample_queue_delete_hold", "operation_review_provider_completion_hold",
        "operation_review_generation_insert", "operation_review_generation_enter",
        "operation_review_generation_monotonic", "operation_review_retry_admit",
        "operation_review_decisions_queue_delete",
        "provider_fetch_operation_queue_replacement_insert",
        "provider_fetch_operation_queue_replacement_update",
        "provider_fetch_operation_queue_insert", "provider_fetch_operation_queue_update",
        "provider_fetch_operation_queue_delete", "queue_creation_identity_no_rebind",
        "queue_retained_id_insert_guard", "queue_retained_id_update_guard",
        "queue_rowid_update_guard", "restored_account_queue_insert",
        "restored_account_queue_update", "restored_account_queue_delete",
        "queue_scheduled_instance_valid_id", "queue_scheduled_instance_no_reuse",
        "queue_scheduled_instance_issue", "scheduled_send_original_available_immutable",
        "local_import_operation_insert", "local_import_operation_update",
        "local_import_operation_delete"
    };

    private static readonly HashSet<string> QueueIndexes = new(StringComparer.Ordinal)
    {
        "ix_operation_queue_status_created", "ix_operation_queue_status_available_created",
        "ix_operation_queue_replay_claim", "ix_operation_queue_badge_attention",
        "ix_operation_queue_message_order", "ix_operation_queue_held_send"
    };

    private static readonly IReadOnlyDictionary<string, string> ReferencingTriggers =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["draft_preparation_cancellations_insert_guard"] = "draft_preparation_cancellations",
            ["draft_publications_insert_admission"] = "draft_publications",
            ["imap_destination_scan_intents_admit"] = "imap_destination_scan_intents"
        };

    // The effective column shape after migrations 0001, 0005, 0016, 0025,
    // 0060, 0070, 0072 and 0092. Names alone cannot admit a lossless rebuild:
    // an altered affinity, default, nullability or primary key would change
    // the meaning of copied rows even when every name remained identical.
    private static readonly QueueColumn[] QueueColumns =
    [
        new("id", "TEXT", true, null, 1),
        new("kind", "TEXT", true, null, 0),
        new("account_id", "TEXT", true, null, 0),
        new("message_id", "TEXT", false, null, 0),
        new("created_at_utc", "TEXT", true, null, 0),
        new("payload", "TEXT", true, null, 0),
        new("attempt_count", "INTEGER", true, null, 0),
        new("last_attempt_at_utc", "TEXT", false, null, 0),
        new("last_error", "TEXT", false, null, 0),
        new("status", "TEXT", true, null, 0),
        new("available_at_utc", "TEXT", false, null, 0),
        new("lease_owner", "TEXT", false, null, 0),
        new("lease_expires_at_utc", "TEXT", false, null, 0),
        new("undo_presentation_generation", "TEXT", false, null, 0),
        new("review_generation", "INTEGER", true, "0", 0),
        new("original_available_at_utc", "TEXT", false, null, 0),
        new("creation_incarnation_id", "TEXT", false, null, 0),
        new("creation_provider_kind", "TEXT", false, null, 0),
        new("creation_primary_address", "TEXT", false, null, 0),
        new("creation_principal_issuer", "TEXT", false, null, 0),
        new("creation_principal_subject", "TEXT", false, null, 0),
        new("creation_principal_tenant_id", "TEXT", false, null, 0),
        new("creation_imap_writer_generation", "TEXT", false, null, 0),
        new("creation_imap_authority_digest", "TEXT", false, null, 0),
        new("undo_window_seconds", "INTEGER", false, null, 0)
    ];

    private sealed record QueueColumn(string Name, string DeclaredType, bool NotNull,
        string? DefaultSql, int PrimaryKeyPosition);

    private sealed record SchemaObject(string Type, string Name, string TableName, string? Sql);

    internal sealed record Inventory(long? RowCount, long? MinimumRowId, long? MaximumRowId,
        IReadOnlyList<string> Findings)
    {
        // A caller must not interpret a clean object inventory as permission to
        // drop the old table. The separate definition/recovery admission is absent.
        internal bool CanRebuild => false;
    }

    internal static async Task<Inventory> InspectAsync(SqliteConnection connection,
        SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("Queue schema inventory requires an open SQLite connection.");
        cancellationToken.ThrowIfCancellationRequested();
        var findings = new List<string>();
        var objects = await ReadSchemaAsync(connection, transaction, findings, cancellationToken);
        // A too-large schema makes the returned object inventory incomplete.
        // Do not let the foreign-key pragma scan every live table after that
        // bound has already failed; this inspection is read-only and held.
        if (findings.Contains(SchemaObjectLimitFinding))
            return new Inventory(null, null, null, findings.AsReadOnly());
        var queueTable = objects.Where(item => item.Type == "table" && item.Name == "operation_queue").ToArray();
        var queueTableSql = queueTable.Length == 1 ? queueTable[0].Sql : null;
        if (queueTable.Length != 1 || queueTable[0].TableName != "operation_queue" ||
            queueTableSql is null ||
            queueTableSql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
            findings.Add("The rowid operation_queue table is missing or has an unexpected form.");

        CompareNames(objects.Where(item => item.Type == "trigger" && item.TableName == "operation_queue")
            .Select(item => item.Name), QueueTriggers, "queue trigger", findings);
        CompareNames(objects.Where(item => item.Type == "index" && item.TableName == "operation_queue" &&
            item.Sql is not null).Select(item => item.Name), QueueIndexes, "queue index", findings);
        CompareNames(objects.Where(item => item.Type == "index" && item.TableName == "operation_queue" &&
            item.Sql is null).Select(item => item.Name),
            new HashSet<string>(StringComparer.Ordinal) { "sqlite_autoindex_operation_queue_1" },
            "queue primary-key index", findings);

        var referencing = objects.Where(item => item.TableName != "operation_queue" && item.Sql is not null &&
            item.Sql.Contains("operation_queue", StringComparison.OrdinalIgnoreCase)).ToArray();
        CompareNames(referencing.Where(item => item.Type == "trigger").Select(item => item.Name),
            ReferencingTriggers.Keys.ToHashSet(StringComparer.Ordinal),
            "other-table queue-reference trigger", findings);
        foreach (var item in referencing)
        {
            if (item.Type == "trigger" &&
                ReferencingTriggers.TryGetValue(item.Name, out var expectedOwner))
            {
                if (item.TableName != expectedOwner)
                    findings.Add($"Queue-reference trigger {item.Name} moved to {item.TableName}.");
                continue;
            }
            if (item.Type == "table" && item.Name == "operation_review_decisions") continue;
            findings.Add($"Unreviewed queue schema dependency: {item.Type} {item.Name}.");
        }
        if (!referencing.Any(item => item.Type == "table" && item.Name == "operation_review_decisions"))
            findings.Add("The operation review decision table reference is missing.");

        await InspectHistoryAsync(connection, transaction, objects, findings, cancellationToken);
        await InspectColumnsAsync(connection, transaction, queueTable.Length == 1 &&
            queueTableSql is not null, findings, cancellationToken);
        await InspectForeignKeysAsync(connection, transaction, findings, cancellationToken);

        long? rowCount = null;
        long? minimumRowId = null;
        long? maximumRowId = null;
        if (queueTable.Length == 1 && queueTableSql is not null &&
            !queueTableSql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*), COUNT(DISTINCT rowid), MIN(rowid), MAX(rowid) FROM operation_queue;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                findings.Add("The queue rowid inventory could not be read.");
            else
            {
                rowCount = reader.GetInt64(0);
                if (reader.GetInt64(1) != rowCount)
                    findings.Add("Queue rowids are not one-to-one with queue rows.");
                minimumRowId = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                maximumRowId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                if (maximumRowId == long.MaxValue)
                    findings.Add("The queue rowid sequence is exhausted.");
            }
        }

        findings.Add("Reviewed SQL-definition fingerprints and a WAL-consistent recovery/space admission are still required.");
        return new Inventory(rowCount, minimumRowId, maximumRowId, findings.AsReadOnly());
    }

    private static async Task<List<SchemaObject>> ReadSchemaAsync(SqliteConnection connection,
        SqliteTransaction? transaction, List<string> findings, CancellationToken cancellationToken)
    {
        var objects = new List<SchemaObject>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Limit what the ADO reader can materialize. SQLite may inspect a long
        // value for length, but an unbounded live definition/name never becomes a
        // managed string or a member of this returned inventory. No live SQL is run.
        command.CommandText = """
            SELECT
                CASE WHEN typeof(type)='text' AND length(CAST(type AS BLOB))<=$typeLimit
                    THEN type END,
                CASE WHEN typeof(name)='text' AND length(CAST(name AS BLOB))<=$nameLimit
                    THEN name END,
                CASE WHEN typeof(tbl_name)='text' AND length(CAST(tbl_name AS BLOB))<=$nameLimit
                    THEN tbl_name END,
                CASE WHEN typeof(sql)='text' AND length(sql)<=$sqlLimit
                    AND length(CAST(sql AS BLOB))<=$sqlLimit THEN sql END,
                length(CAST(type AS BLOB)), length(CAST(name AS BLOB)),
                length(CAST(tbl_name AS BLOB)), length(sql),
                length(CAST(sql AS BLOB))
            FROM main.sqlite_schema
            WHERE type IN ('table','index','trigger','view')
            LIMIT $objectLimit;
            """;
        command.Parameters.AddWithValue("$typeLimit", MaximumTypeBytes);
        command.Parameters.AddWithValue("$nameLimit", MaximumIdentifierBytes);
        command.Parameters.AddWithValue("$sqlLimit", MaximumDefinitionBytes);
        command.Parameters.AddWithValue("$objectLimit", MaximumSchemaObjects + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var schemaRows = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            // Count every physical schema row, including a row whose bounded
            // identifier projection is invalid and therefore skipped below.
            // Otherwise many rejected rows could evade the inventory limit.
            if (++schemaRows > MaximumSchemaObjects)
            {
                findings.Add(SchemaObjectLimitFinding);
                break;
            }
            var typeBytes = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
            var nameBytes = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
            var tableBytes = reader.IsDBNull(6) ? 0 : reader.GetInt64(6);
            var sqlCharacters = reader.IsDBNull(7) ? 0 : reader.GetInt64(7);
            var sqlBytes = reader.IsDBNull(8) ? 0 : reader.GetInt64(8);
            if (typeBytes > MaximumTypeBytes || nameBytes > MaximumIdentifierBytes ||
                tableBytes > MaximumIdentifierBytes || reader.IsDBNull(0) ||
                reader.IsDBNull(1) || reader.IsDBNull(2))
            {
                findings.Add("Oversized or invalid schema object identifier/type.");
                continue;
            }
            if (sqlCharacters > MaximumDefinitionBytes || sqlBytes > MaximumDefinitionBytes)
                findings.Add("Oversized schema definition.");
            objects.Add(new SchemaObject(reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return objects;
    }

    private static void CompareNames(IEnumerable<string> liveNames, HashSet<string> expectedNames,
        string label, List<string> findings)
    {
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in liveNames)
            if (!observed.Add(name)) findings.Add($"Duplicate {label}: {name}.");
        foreach (var name in expectedNames.Except(observed, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
            findings.Add($"Missing {label}: {name}.");
        foreach (var name in observed.Except(expectedNames, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
            findings.Add($"Unreviewed {label}: {name}.");
    }

    private static async Task InspectHistoryAsync(SqliteConnection connection, SqliteTransaction? transaction,
        IReadOnlyList<SchemaObject> objects, List<string> findings, CancellationToken cancellationToken)
    {
        if (!objects.Any(item => item.Type == "table" && item.Name == "schema_migrations"))
        {
            findings.Add("The migration history table is missing.");
            return;
        }
        var observed = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CASE WHEN typeof(id)='text' AND length(CAST(id AS BLOB))<=$idLimit
                THEN id END
            FROM schema_migrations LIMIT $historyLimit;
            """;
        command.Parameters.AddWithValue("$idLimit", MaximumIdentifierBytes);
        command.Parameters.AddWithValue("$historyLimit", SqliteSchema.Migrations.Count + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var historyRows = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            historyRows++;
            if (historyRows > SqliteSchema.Migrations.Count)
            {
                findings.Add("The migration history exceeds the reviewed baseline.");
                break;
            }
            if (reader.IsDBNull(0))
            {
                findings.Add("Oversized or invalid migration history ID.");
                continue;
            }
            if (!observed.Add(reader.GetString(0))) findings.Add("Duplicate migration history ID.");
        }
        var expected = SqliteSchema.Migrations.Select(migration => migration.Id).ToHashSet(StringComparer.Ordinal);
        CompareNames(observed, expected, "migration history ID", findings);
        // 0080 is reserved and uninstalled. The appended migrations add
        // account-removal custody, message sidecars, provider fetch witnesses
        // or the dormant Stop journal/retirement admissions, followed by the
        // Undo Send window, coherent Files observation tables, and the
        // independent message-folder placement generation and the dormant
        // original Rules execution journal.
        // This count/identity check is diagnostic, not a SQL-definition proof.
        if (SqliteSchema.CurrentVersion != ReviewedInstalledMigrationCount ||
            SqliteSchema.Migrations.Count != ReviewedInstalledMigrationCount ||
            SqliteSchema.Migrations.Any(migration => migration.Id.StartsWith("0080_", StringComparison.Ordinal)) ||
            SqliteSchema.Migrations[79].Id != SqliteSchema.AccountRemovalPopLifecycleMigrationId ||
            SqliteSchema.Migrations[80].Id != SqliteSchema.AccountRemovalPhotoPointerPreimageMigrationId ||
            SqliteSchema.Migrations[81].Id != SqliteSchema.AccountRemovalContactWriteFenceMigrationId ||
            SqliteSchema.Migrations[82].Id != SqliteSchema.MessageRowIncarnationMigrationId ||
            SqliteSchema.Migrations[83].Id != SqliteSchema.MessageMimeListEvidenceMigrationId ||
            SqliteSchema.Migrations[84].Id != SqliteSchema.LocalImportMimeListEvidenceMigrationId ||
            SqliteSchema.Migrations[85].Id != SqliteSchema.GmailCategoryObservationMigrationId ||
            SqliteSchema.Migrations[86].Id != SqliteSchema.ProviderFetchAccountIncarnationMigrationId ||
            SqliteSchema.Migrations[87].Id != SqliteSchema.ProviderContentStopJournalMigrationId ||
            SqliteSchema.Migrations[88].Id != SqliteSchema.ProviderContentStopRetirementAdmissionMigrationId ||
            SqliteSchema.Migrations[89].Id != SqliteSchema.ProviderContentStopOrdinaryRetirementMigrationId ||
            SqliteSchema.Migrations[90].Id != SqliteSchema.UndoSendWindowMigrationId ||
            SqliteSchema.Migrations[91].Id != SqliteSchema.AttachmentMemoryWindowMigrationId ||
            SqliteSchema.Migrations[92].Id != SqliteSchema.MessageFolderPlacementMigrationId ||
            SqliteSchema.Migrations[93].Id != SqliteSchema.RuleOriginalExecutionJournalMigrationId)
            findings.Add("The installed migration sequence has changed from the reviewed 94-entry inventory baseline.");
    }

    private static async Task InspectColumnsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        bool tableExists, List<string> findings, CancellationToken cancellationToken)
    {
        if (!tableExists) return;
        var position = 0;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA main.table_xinfo('operation_queue');";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (position >= QueueColumns.Length)
            {
                findings.Add("The queue has more columns than the reviewed 25-column baseline.");
                break;
            }

            // The table SQL was admitted within MaximumDefinitionBytes before this
            // pragma is read. A missing/wrong type or default is a finding, not a
            // request to interpret an untrusted live SQL definition.
            var expected = QueueColumns[position];
            var actualName = reader.IsDBNull(1) ? null : reader.GetString(1);
            var actualType = reader.IsDBNull(2) ? null : reader.GetString(2);
            var actualDefault = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (reader.GetInt64(0) != position ||
                actualName != expected.Name ||
                actualType != expected.DeclaredType ||
                reader.GetInt64(3) != (expected.NotNull ? 1 : 0) ||
                actualDefault != expected.DefaultSql ||
                reader.GetInt64(5) != expected.PrimaryKeyPosition ||
                reader.GetInt64(6) != 0)
                findings.Add($"Queue column metadata differs from the reviewed baseline at position {position}.");
            position++;
        }
        if (position != QueueColumns.Length)
            findings.Add("The queue column count differs from the reviewed 25-column baseline.");
    }

    private static async Task InspectForeignKeysAsync(SqliteConnection connection, SqliteTransaction? transaction,
        List<string> findings, CancellationToken cancellationToken)
    {
        var count = 0;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The table-valued pragma receives the bound schema row name as data.
        // No SQL definition or identifier captured from sqlite_schema is executed.
        command.CommandText = """
            SELECT
                CASE WHEN typeof(owner.name)='text' AND
                    length(CAST(owner.name AS BLOB))<=$nameLimit THEN owner.name END,
                fk.id, fk.seq,
                CASE WHEN typeof(fk."table")='text' AND
                    length(CAST(fk."table" AS BLOB))<=$nameLimit THEN fk."table" END,
                CASE WHEN typeof(fk."from")='text' AND
                    length(CAST(fk."from" AS BLOB))<=$nameLimit THEN fk."from" END,
                CASE WHEN typeof(fk."to")='text' AND
                    length(CAST(fk."to" AS BLOB))<=$nameLimit THEN fk."to" END,
                CASE WHEN typeof(fk.on_update)='text' AND
                    length(CAST(fk.on_update AS BLOB))<=$typeLimit THEN fk.on_update END,
                CASE WHEN typeof(fk.on_delete)='text' AND
                    length(CAST(fk.on_delete AS BLOB))<=$typeLimit THEN fk.on_delete END,
                CASE WHEN typeof(fk.match)='text' AND
                    length(CAST(fk.match AS BLOB))<=$typeLimit THEN fk.match END
            FROM main.sqlite_schema AS owner
            JOIN pragma_foreign_key_list(owner.name) AS fk
            WHERE owner.type='table' AND fk."table" COLLATE NOCASE = 'operation_queue'
            LIMIT $foreignKeyLimit;
            """;
        command.Parameters.AddWithValue("$nameLimit", MaximumIdentifierBytes);
        command.Parameters.AddWithValue("$typeLimit", MaximumTypeBytes);
        command.Parameters.AddWithValue("$foreignKeyLimit", MaximumSchemaObjects + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            count++;
            if (count > MaximumSchemaObjects)
            {
                findings.Add("The queue foreign-key inventory exceeds its bound.");
                break;
            }
            if (Enumerable.Range(0, 9).Any(reader.IsDBNull))
            {
                findings.Add("Oversized or invalid foreign-key owner, column, or action.");
                continue;
            }
            if (count != 1 || reader.GetString(0) != "operation_review_decisions" ||
                reader.GetInt64(1) != 0 || reader.GetInt64(2) != 0 ||
                reader.GetString(3) != "operation_queue" ||
                reader.GetString(4) != "operation_id" || reader.GetString(5) != "id" ||
                reader.GetString(6) != "NO ACTION" || reader.GetString(7) != "CASCADE" ||
                reader.GetString(8) != "NONE")
                findings.Add($"Unreviewed foreign-key definition into operation_queue from {reader.GetString(0)}.");
        }
        if (count != 1)
            findings.Add("The expected single operation review decision foreign key is missing or duplicated.");
    }
}
