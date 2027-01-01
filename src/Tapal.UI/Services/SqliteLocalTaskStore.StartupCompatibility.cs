// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    // These declarations serve both the original initializer and its pre-DDL
    // admission. The first eighteen fields are required; each later field is an
    // independently restartable original addition, not a portable-restore gate.
    private sealed record TaskStartupColumn(string Name, string Type, bool NotNull = false,
        int PrimaryKey = 0, string? DefaultSql = null, bool ExplicitNull = false)
    {
        internal string Definition => Name + " " + Type +
            (PrimaryKey != 0 ? " PRIMARY KEY" : "") +
            (NotNull ? " NOT NULL" : ExplicitNull ? " NULL" : "") +
            (DefaultSql is null ? "" : " DEFAULT " + DefaultSql);
        internal string AddStatement => "ALTER TABLE local_tasks ADD COLUMN " + Definition + ";";
    }

    private static readonly TaskStartupColumn[] TaskStartupBaseColumns =
    [
        new("id", "TEXT", true, 1), new("title", "TEXT", true),
        new("notes", "TEXT", true), new("status", "TEXT", true),
        new("created_at_utc", "TEXT", true), new("updated_at_utc", "TEXT", true),
        new("due_at_utc", "TEXT", ExplicitNull: true),
        new("reminder_at_utc", "TEXT", ExplicitNull: true),
        new("completed_at_utc", "TEXT", ExplicitNull: true),
        new("source_message_id", "TEXT", ExplicitNull: true),
        new("source_account_id", "TEXT", ExplicitNull: true),
        new("source_message_subject", "TEXT", ExplicitNull: true),
        new("source_sender", "TEXT", ExplicitNull: true),
        new("writeback_review_state", "TEXT", true),
        new("writeback_provider_account_id", "TEXT", ExplicitNull: true),
        new("reminder_notified_at_utc", "TEXT", ExplicitNull: true),
        new("native_scheduled_at_utc", "TEXT", ExplicitNull: true),
        new("native_scheduled_for_utc", "TEXT", ExplicitNull: true)
    ];
    private static readonly TaskStartupColumn ReminderVersionColumn = new("reminder_version", "TEXT", ExplicitNull: true);
    private static readonly TaskStartupColumn CreationOperationColumn = new("creation_operation_id", "TEXT", ExplicitNull: true);
    private static readonly TaskStartupColumn TaskIncarnationColumn = new("task_incarnation", "TEXT", ExplicitNull: true);
    private static readonly TaskStartupColumn SourceAccountIncarnationColumn = new("source_account_incarnation_id", "TEXT", ExplicitNull: true);
    private static readonly TaskStartupColumn SourceMessageIncarnationColumn = new("source_message_local_incarnation_token", "TEXT", ExplicitNull: true);
    private static readonly TaskStartupColumn PriorityColumn = new("priority", "TEXT", true, DefaultSql: "'None'");
    private static readonly TaskStartupColumn ListIdColumn = new("list_id", "TEXT", ExplicitNull: true);
    private static readonly TaskStartupColumn[] TaskStartupAdditions =
    [ ReminderVersionColumn, CreationOperationColumn, TaskIncarnationColumn,
        SourceAccountIncarnationColumn, SourceMessageIncarnationColumn, PriorityColumn, ListIdColumn ];
    private static readonly TaskStartupColumn[] TaskMetadataColumns =
    [ new("key", "TEXT", true, 1), new("value", "TEXT", true) ];
    private static readonly TaskStartupColumn[] TaskListColumns =
    [ new("id", "TEXT", true, 1), new("name", "TEXT", true),
        new("created_at_utc", "TEXT", true), new("updated_at_utc", "TEXT", true),
        new("revision", "INTEGER", true) ];
    private static readonly TaskStartupColumn[] TaskMigrationLedgerColumns =
    [ new("version", "INTEGER", true, 1), new("name", "TEXT", true),
        new("checksum_sha384", "TEXT", true), new("app_version", "TEXT", true),
        new("applied_utc", "TEXT", true) ];

    private sealed record TaskStartupIndex(string Name, string Table, string Definition)
    {
        internal string CreateStatement => Definition + ";";
    }
    private static readonly TaskStartupIndex TaskListNameIndex =
        new("ux_local_task_lists_name", "local_task_lists", "CREATE UNIQUE INDEX IF NOT EXISTS ux_local_task_lists_name\n    ON local_task_lists(name COLLATE TAPAL_TASK_ID_NOCASE)");
    private static readonly TaskStartupIndex TaskActiveDueIndex =
        new("ix_local_tasks_active_due", "local_tasks", "CREATE INDEX IF NOT EXISTS ix_local_tasks_active_due\n    ON local_tasks(status, due_at_utc, updated_at_utc DESC)");
    private static readonly TaskStartupIndex TaskPendingReminderIndex =
        new("ix_local_tasks_pending_reminder", "local_tasks", "CREATE INDEX IF NOT EXISTS ix_local_tasks_pending_reminder\n    ON local_tasks(status, reminder_notified_at_utc, reminder_at_utc)");
    private static readonly TaskStartupIndex TaskNativeReminderIndex =
        new("ix_local_tasks_native_reminder", "local_tasks", "CREATE INDEX IF NOT EXISTS ix_local_tasks_native_reminder\n    ON local_tasks(native_scheduled_at_utc, native_scheduled_for_utc)");
    private static readonly TaskStartupIndex TaskCreationOperationIndex =
        new("ux_local_tasks_creation_operation", "local_tasks", "CREATE UNIQUE INDEX IF NOT EXISTS ux_local_tasks_creation_operation ON local_tasks(creation_operation_id) WHERE creation_operation_id IS NOT NULL");
    private static readonly TaskStartupIndex TaskIncarnationIndex =
        new("ux_local_tasks_incarnation", "local_tasks", "CREATE UNIQUE INDEX IF NOT EXISTS ux_local_tasks_incarnation ON local_tasks(task_incarnation) WHERE task_incarnation IS NOT NULL");
    private static readonly TaskStartupIndex[] TaskStartupIndexes =
    [ TaskListNameIndex, TaskActiveDueIndex, TaskPendingReminderIndex,
        TaskNativeReminderIndex, TaskCreationOperationIndex, TaskIncarnationIndex ];
    private const string TaskFtsCreateStatement = """
        CREATE VIRTUAL TABLE IF NOT EXISTS local_tasks_fts USING fts5(
            task_id UNINDEXED,
            title,
            notes,
            source_subject,
            source_sender
        );
        """;

    private static string TaskTableCreateStatement(string name, IEnumerable<TaskStartupColumn> columns) =>
        "CREATE TABLE IF NOT EXISTS " + name + " (\n    " +
        string.Join(",\n    ", columns.Select(column => column.Definition)) + "\n);";
    private static string InitialTaskSchemaStatement() =>
        "PRAGMA foreign_keys = ON;\nPRAGMA busy_timeout = 10000;\nPRAGMA journal_mode = WAL;\nPRAGMA synchronous = NORMAL;\n\n" +
        TaskTableCreateStatement("local_task_metadata", TaskMetadataColumns) + "\n\n" +
        TaskTableCreateStatement("local_task_lists", TaskListColumns) + "\n" + TaskListNameIndex.CreateStatement + "\n\n" +
        TaskTableCreateStatement("local_tasks", TaskStartupBaseColumns.Concat(
            new[] { ReminderVersionColumn, CreationOperationColumn, SourceAccountIncarnationColumn, SourceMessageIncarnationColumn })) + "\n\n" +
        string.Join("\n", new[] { TaskActiveDueIndex, TaskPendingReminderIndex, TaskNativeReminderIndex }.Select(index => index.CreateStatement)) + "\n\n" + TaskFtsCreateStatement;

    private sealed record TaskStartupObject(string Type, string Name, string Table, string? Sql);
    private static InvalidDataException TaskStartupCompatibilityHeld() =>
        new("The Task database schema is unsupported or incomplete; initialization changes were refused.");

    private async Task RequireTaskStartupCompatibilityAsync(SqliteConnection connection, CancellationToken token)
    {
        // One actual read transaction binds the bounded schema and column reads.
        // It is retired before the original WAL command. This is not an external
        // process lock, a cold baseline or authority to repair an unknown format.
        token.ThrowIfCancellationRequested();
        var transaction = CreateTaskPhysical(() => connection.BeginTransaction(deferred: true));
        await using var transactionOwner = RetainTaskPhysical(transaction);
        try
        {
            var objects = new Dictionary<string, TaskStartupObject>(StringComparer.Ordinal);
            var command = CreateTaskPhysical(() => connection.CreateCommand());
            await using (var commandOwner = RetainTaskPhysical(command))
            {
                try
                {
                    command.Transaction = transaction;
                    command.CommandText = """
                        SELECT type,name,tbl_name,sql,typeof(name),typeof(tbl_name),typeof(sql),
                            length(CAST(name AS BLOB)),length(CAST(tbl_name AS BLOB)),length(CAST(sql AS BLOB))
                        FROM main.sqlite_schema ORDER BY name COLLATE BINARY LIMIT 33;
                        """;
                    var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token));
                    await using var readerOwner = RetainTaskPhysical(reader);
                    try
                    {
                        while (await reader.ReadAsync(token))
                        {
                            if (objects.Count == 32 || reader.GetString(4) != "text" || reader.GetString(5) != "text" ||
                                reader.GetString(6) is not ("text" or "null") || reader.GetInt64(7) is <= 0 or > 128 ||
                                reader.GetInt64(8) is <= 0 or > 128 || (!reader.IsDBNull(9) && reader.GetInt64(9) > 8192))
                                throw TaskStartupCompatibilityHeld();
                            var item = new TaskStartupObject(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                                reader.IsDBNull(3) ? null : reader.GetString(3));
                            if (!objects.TryAdd(item.Name, item)) throw TaskStartupCompatibilityHeld();
                        }
                    }
                    catch (Exception body) { readerOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
                }
                catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
            }

            foreach (var item in objects.Values)
            {
                if (item.Type == "table")
                {
                    if (item.Table != item.Name || item.Sql is null) throw TaskStartupCompatibilityHeld();
                    switch (item.Name)
                    {
                        case "local_tasks":
                            var columns = await ReadTaskStartupColumnsAsync(connection, transaction, item.Name, true, TaskStartupBaseColumns, token);
                            RequireTaskStartupSql(item.Sql, TaskTableCreateStatement(item.Name, columns));
                            break;
                        case "local_task_metadata":
                            await ReadTaskStartupColumnsAsync(connection, transaction, item.Name, false, TaskMetadataColumns, token);
                            RequireTaskStartupSql(item.Sql, TaskTableCreateStatement(item.Name, TaskMetadataColumns));
                            break;
                        case "local_task_lists":
                            await ReadTaskStartupColumnsAsync(connection, transaction, item.Name, false, TaskListColumns, token);
                            RequireTaskStartupSql(item.Sql, TaskTableCreateStatement(item.Name, TaskListColumns));
                            break;
                        case "_innvt_schema_migrations":
                            await ReadTaskStartupColumnsAsync(connection, transaction, item.Name, false, TaskMigrationLedgerColumns, token);
                            RequireTaskStartupSql(item.Sql, TaskTableCreateStatement(item.Name, TaskMigrationLedgerColumns));
                            break;
                        case "local_tasks_fts": RequireTaskStartupSql(item.Sql, TaskFtsCreateStatement); break;
                        default:
                            if (!TaskFtsShadowDefinition(item.Name, out var definition, out var withoutRowId) ||
                                !objects.ContainsKey("local_tasks_fts") || !TaskFtsShadowSqlMatches(item.Sql, item.Name, definition, withoutRowId))
                                throw TaskStartupCompatibilityHeld();
                            break;
                    }
                }
                else if (item.Type == "index")
                {
                    if (!objects.TryGetValue(item.Table, out var table) || table.Type != "table") throw TaskStartupCompatibilityHeld();
                    var index = TaskStartupIndexes.FirstOrDefault(candidate => candidate.Name == item.Name && candidate.Table == item.Table);
                    if (index is not null) RequireTaskStartupSql(item.Sql, index.CreateStatement);
                    else if (item.Sql is not null || item.Name != "sqlite_autoindex_" + item.Table + "_1" ||
                        (item.Table is not ("local_tasks" or "local_task_metadata" or "local_task_lists") &&
                         (TaskFtsShadows.FirstOrDefault(shadow => shadow.Name == item.Table) is not { WithoutRowId: true } ||
                          table.Sql is null || TaskStartupSql(table.Sql).EndsWith(TaskStartupSql("WITHOUT ROWID"), StringComparison.Ordinal))))
                        throw TaskStartupCompatibilityHeld();
                }
                else throw TaskStartupCompatibilityHeld();
            }
            // FTS5 creation is atomic. Missing the entire derived family is a
            // supported legacy stage; a present parent needs all five shadows.
            if (objects.ContainsKey("local_tasks_fts"))
                foreach (var shadow in TaskFtsShadows)
                    if (!objects.ContainsKey(shadow.Name)) throw TaskStartupCompatibilityHeld();
            await transaction.CommitAsync(token);
        }
        catch (Exception body) { transactionOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }

    private static async Task<IReadOnlyList<TaskStartupColumn>> ReadTaskStartupColumnsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string table, bool allowTaskAdditions,
        IReadOnlyList<TaskStartupColumn> required, CancellationToken token)
    {
        var columns = new List<TaskStartupColumn>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var commandOwner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT cid,name,type,[notnull],dflt_value,pk,hidden,
                    typeof(name),typeof(type),typeof(dflt_value),length(CAST(name AS BLOB)),length(CAST(type AS BLOB)),length(CAST(dflt_value AS BLOB))
                FROM pragma_table_xinfo($table,'main') ORDER BY cid LIMIT 27;
                """;
            command.Parameters.AddWithValue("$table", table);
            var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token));
            await using var readerOwner = RetainTaskPhysical(reader);
            try
            {
                while (await reader.ReadAsync(token))
                {
                    if (columns.Count == 25 || reader.GetInt64(0) != columns.Count || reader.GetString(7) != "text" ||
                        reader.GetString(8) != "text" || reader.GetString(9) is not ("text" or "null") ||
                        reader.GetInt64(10) is <= 0 or > 128 || reader.GetInt64(11) is < 0 or > 32 ||
                        (!reader.IsDBNull(12) && reader.GetInt64(12) > 32)) throw TaskStartupCompatibilityHeld();
                    var name = reader.GetString(1);
                    var expected = columns.Count < required.Count ? required[columns.Count] :
                        allowTaskAdditions ? TaskStartupAdditions.FirstOrDefault(column => column.Name == name) : null;
                    if (expected is null || name != expected.Name || !seen.Add(name) || reader.GetString(2) != expected.Type ||
                        reader.GetInt64(3) != (expected.NotNull ? 1 : 0) || reader.GetInt64(5) != expected.PrimaryKey ||
                        reader.GetInt64(6) != 0 || (reader.IsDBNull(4) ? null : reader.GetString(4)) != expected.DefaultSql)
                        throw TaskStartupCompatibilityHeld();
                    columns.Add(expected);
                }
                if (columns.Count < required.Count) throw TaskStartupCompatibilityHeld();
                return columns.AsReadOnly();
            }
            catch (Exception body) { readerOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
        }
        catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }

    // Default-content, default-columnsize, five-column FTS5. The named forms
    // below come from SQLite's FTS5 storage/index declarations, including its
    // documented SQLITE_FTS5_NO_WITHOUT_ROWID build alternative. No prefix grant.
    private sealed record TaskFtsShadow(string Name, string Definition, bool WithoutRowId = false);
    private static readonly TaskFtsShadow[] TaskFtsShadows =
    [
        new("local_tasks_fts_data", "id INTEGER PRIMARY KEY, block BLOB"),
        new("local_tasks_fts_idx", "segid, term, pgno, PRIMARY KEY(segid, term)", true),
        new("local_tasks_fts_content", "id INTEGER PRIMARY KEY, c0, c1, c2, c3, c4"),
        new("local_tasks_fts_docsize", "id INTEGER PRIMARY KEY, sz BLOB"),
        new("local_tasks_fts_config", "k PRIMARY KEY, v", true)
    ];
    private static bool TaskFtsShadowDefinition(string name, out string definition, out bool withoutRowId)
    {
        var shadow = TaskFtsShadows.FirstOrDefault(candidate => candidate.Name == name);
        definition = shadow?.Definition ?? "";
        withoutRowId = shadow?.WithoutRowId ?? false;
        return shadow is not null;
    }
    private static bool TaskFtsShadowSqlMatches(string actual, string name, string definition, bool withoutRowId)
    {
        foreach (var identifier in new[] { "'" + name + "'", name })
        {
            var expected = "CREATE TABLE " + identifier + "(" + definition + ")";
            if (TaskStartupSql(actual) == TaskStartupSql(expected) ||
                (withoutRowId && TaskStartupSql(actual) == TaskStartupSql(expected + " WITHOUT ROWID"))) return true;
        }
        return false;
    }
    private static void RequireTaskStartupSql(string? actual, string expected)
    { if (actual is null || TaskStartupSql(actual) != TaskStartupSql(expected)) throw TaskStartupCompatibilityHeld(); }
    private static string TaskStartupSql(string sql)
    {
        // Compare only our closed declarations. Preserve literal bytes/case and
        // quoted boundaries; do not normalize string values into identifiers.
        var tokens = new List<string>();
        var word = new StringBuilder();
        void EndWord()
        { if (word.Length != 0) { tokens.Add(word.ToString()); word.Clear(); } }
        for (var i = 0; i < sql.Length; i++)
        {
            var value = sql[i];
            if (char.IsAsciiLetterOrDigit(value) || value == '_') word.Append(char.ToUpperInvariant(value));
            else if (value is '\'' or '"')
            {
                EndWord();
                var quoted = new StringBuilder().Append(value);
                var closed = false;
                while (++i < sql.Length)
                {
                    quoted.Append(sql[i]);
                    if (sql[i] != value) continue;
                    if (i + 1 < sql.Length && sql[i + 1] == value) quoted.Append(sql[++i]);
                    else { closed = true; break; }
                }
                if (!closed) throw TaskStartupCompatibilityHeld();
                tokens.Add(quoted.ToString());
            }
            else
            { EndWord(); if (!char.IsWhiteSpace(value)) tokens.Add(value.ToString()); }
        }
        EndWord();
        if (tokens.Count != 0 && tokens[^1] == ";") tokens.RemoveAt(tokens.Count - 1);
        var optional = tokens.Count > 1 && tokens[1] is "UNIQUE" or "VIRTUAL" ? 3 : 2;
        if (tokens.Count >= optional + 3 && tokens[optional] == "IF" &&
            tokens[optional + 1] == "NOT" && tokens[optional + 2] == "EXISTS") tokens.RemoveRange(optional, 3);
        return string.Join("\u001f", tokens);
    }
}
