using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    // Explicit original existing-only observer store; no configured participant,
    // selected startup, source episode, Initialize, legacy import or Save.
    public async Task<SupportedRestoreTaskRestartObservation> ObserveOriginalRestoreOutcomeAsync(
        SupportedRestoreTaskRestartRequest request, CancellationToken token)
    {
        var root = RuleProfileRootIoAdmission.Current ?? throw new TaskSqlOwnershipException();
        root.RequireCurrent();
        if (request.MaximumTaskRows <= 0 || request.MaximumTaskRows > TaskRestoreOutcomeCodec.MaximumRows ||
            TaskRestoreProjection.ObserverCharge(request.MaximumTaskRows, request.MaximumManifestItems) > request.MaximumOwnedMemoryBytes ||
            TaskRestoreProjection.OutcomeStagingCharge(request.MaximumTaskRows) > request.MaximumStagingBytes ||
            request.MaximumOpenDescriptors < 24 + TaskRestoreProjection.RestoreOpenDescriptors) throw new TaskSqlOwnershipException();
        lock (taskProfileGate)
        {
            if (taskProfileParticipant is not null || taskProfileWorkStarted || initialized ||
                TaskMutationCurrent.Value is not null || RestoreTaskCurrent.Value is not null) throw new TaskSqlOwnershipException();
            taskProfileWorkStarted = true;
        }
        var historical = new SupportedRestoreTaskDurableObservation(SupportedRestoreTaskDurableAcknowledgement.Unknown, null, null, null, "Unobserved");
        var current = SupportedRestoreTaskCurrentContent.Unavailable;
        ProfileOwnedDatabaseLease? lifecycle = null; IProfileMutationExecution? execution = null;
        SqliteConnection? connection = null; SqliteTransaction? transaction = null;
        ProfilePhysicalResourceLoan? child = null;
        try
        {
            var directory = Path.GetDirectoryName(databasePath) ?? throw new TaskSqlOwnershipException();
            var receiptLoan = ProfileMutationDomain.CurrentPhysicalResources ?? throw new TaskSqlOwnershipException();
            historical = await SupportedRestoreTaskOutcomeResource.ReadHistoricalAsync(directory, platformServices.SecretStore,
                receiptLoan, request, token).ConfigureAwait(false);
            // An authentic saved ACK remains retained even if Task DB or Main
            // is now missing/changed. Current matching never creates an ACK.
            if (historical.Precommit is not { } precommit) return new(historical, current, "Unobserved", false);
            // A complete authentic precommit permits this current point comparison;
            // it does not promote Unknown to an original saved acknowledgement.
            var presence = ObserveTaskSnapshotStoragePresence(token);
            if (presence == ProfileTaskSqlStoragePresence.Absent) return new(historical, current, "Unobserved", false);
            lifecycle = await root.AcquireLifecycleAsync(databasePath, true, token).ConfigureAwait(false);
            execution = lifecycle.EnterExecution();
            child = ProfileMutationDomain.CurrentPhysicalResources ?? throw new TaskSqlOwnershipException();
            var exactLease = lifecycle; var exactChild = child;
            void RequireExisting()
            {
                root.RequireCurrent();
                if (exactLease.SafeFileHandle.IsClosed || !ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources, exactChild) ||
                    ObserveTaskSnapshotStoragePresence(token) != ProfileTaskSqlStoragePresence.Existing) throw new TaskSqlOwnershipException();
            }
            var context = new TaskExistingReadContext(child, RequireExisting, root.RecordBodyFailure, root.RecordRetirementFailure);
            RequireExisting();
            if (!encryptAtRest) throw new TaskSqlOwnershipException();
            HoldObservedRollbackJournal(token);
            if (await ReadExistingTaskPlaintextHeaderAsync(context, token).ConfigureAwait(false)) throw new PlaintextLocalTaskDatabaseHeldException();
            await ValidateExistingTaskWalHeaderAsync(context, token).ConfigureAwait(false);
            connection = await OpenExistingTaskReadConnectionAsync(context, token).ConfigureAwait(false);
            transaction = await CreateTaskPhysicalAsync(async () =>
                (SqliteTransaction)await connection.BeginTransactionAsync(token).ConfigureAwait(false), child).ConfigureAwait(false);
            current = await CompareOriginalRestoreTasksAsync(connection, transaction, context, precommit, token).ConfigureAwait(false);
            RequireExisting();
            await transaction.CommitAsync(token).ConfigureAwait(false); // read-only point observation
        }
        catch (Exception error) { root.RecordBodyFailure(error); current = SupportedRestoreTaskCurrentContent.Unavailable; }
        finally
        {
            if (transaction is not null && child is not null)
                try { await child.RetireAsync(transaction).ConfigureAwait(false); } catch (Exception error) { root.RecordRetirementFailure(error); }
            if (connection is not null && child is not null)
                try { await child.RetireAsync(connection).ConfigureAwait(false); } catch (Exception error) { root.RecordRetirementFailure(error); }
            if (execution is not null) try { execution.Dispose(); } catch (Exception error) { root.RecordRetirementFailure(error); }
            if (lifecycle is not null) try { await lifecycle.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { root.RecordRetirementFailure(error); }
        }
        return new(historical, current, "Unobserved", false);
    }
    private static SqliteCommand CreateOriginalOutcomeReadCommand(SqliteConnection connection, SqliteTransaction transaction,
        TaskExistingReadContext context, string sql)
    {
        context.Require();
        var command = CreateTaskPhysical(() => connection.CreateCommand(), context.Physical);
        command.Transaction = transaction; command.CommandText = sql; return command;
    }
    private static async Task<SupportedRestoreTaskCurrentContent> CompareOriginalRestoreTasksAsync(SqliteConnection connection,
        SqliteTransaction transaction, TaskExistingReadContext context, SupportedRestoreTaskOutcomeRecord precommit, CancellationToken token)
    {
        // Every physical count and encoded text bound precedes content/map
        // allocation. Names derive from the original sole TaskColumns owner.
        var columns = TaskColumns().Split(", (SELECT", 2, StringSplitOptions.None)[0].Split(", ", StringSplitOptions.None);
        var hasLists = false;
        var command = CreateOriginalOutcomeReadCommand(connection, transaction, context, """
            SELECT (SELECT count(*) FROM main.sqlite_schema WHERE type='table'),
                (SELECT count(*) FROM main.sqlite_schema WHERE type='table' AND name NOT IN
                ('local_tasks','local_task_metadata','local_tasks_fts','local_tasks_fts_data','local_tasks_fts_idx',
                 'local_tasks_fts_content','local_tasks_fts_docsize','local_tasks_fts_config','local_task_lists','_innvt_schema_migrations')),
                (SELECT count(*) FROM local_tasks),(SELECT count(*) FROM local_tasks_fts),
                (SELECT count(*) FROM local_task_metadata WHERE key NOT IN ($store,$counter,$legacy)),
                (SELECT count(*) FROM local_task_metadata),
                (SELECT CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB))=32 AND instr(value,char(0))=0
                    THEN value ELSE NULL END FROM local_task_metadata WHERE key=$store),
                (SELECT CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB)) BETWEEN 1 AND 20 AND instr(value,char(0))=0
                    THEN value ELSE NULL END FROM local_task_metadata WHERE key=$counter),
                (SELECT count(*) FROM main.sqlite_schema WHERE type='table' AND name='local_task_lists'),
                (SELECT count(*) FROM main.sqlite_schema WHERE type='table' AND name='_innvt_schema_migrations');
            """);
        await using var owner = new TaskPhysicalRetirement<SqliteCommand>(command, context.Physical);
        try
        {
            command.Parameters.AddWithValue("$store", LocalTaskIdentityState.StoreMetadataKey);
            command.Parameters.AddWithValue("$counter", LocalTaskIdentityState.CounterMetadataKey);
            command.Parameters.AddWithValue("$legacy", LegacyMigrationKey);
            var rows = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), context.Physical).ConfigureAwait(false);
            await using var rowsOwner = new TaskPhysicalRetirement<SqliteDataReader>(rows, context.Physical);
            try
            {
                if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.FieldCount != 10 || rows.GetInt64(8) is not (0 or 1) || rows.GetInt64(9) is not (0 or 1) ||
                    rows.GetInt64(0) != 8 + rows.GetInt64(8) + rows.GetInt64(9) ||
                    rows.GetInt64(1) != 0 || rows.GetInt64(4) != 0 || rows.GetInt64(5) is < 2 or > 3 || rows.IsDBNull(6) || rows.IsDBNull(7))
                    throw new TaskSqlOwnershipException();
                hasLists = rows.GetInt64(8) == 1;
                if (!hasLists && precommit.ListMaps.Count != 0) return SupportedRestoreTaskCurrentContent.Changed;
                var identity = LocalTaskIdentityState.Parse(rows.GetString(6), rows.GetString(7));
                if (rows.GetInt64(2) != precommit.Maps.Count || rows.GetInt64(3) != precommit.Maps.Count ||
                    identity.StoreIncarnationId != precommit.TaskNamespace || identity.LastIncarnation != precommit.FinalCounter)
                    return SupportedRestoreTaskCurrentContent.Changed;
                if (await rows.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
            }
            catch (Exception error) { rowsOwner.RecordBodyFailure(error); context.RecordBody(error); throw; }
            await rowsOwner.DisposeAsync().ConfigureAwait(false);
            command.Parameters.Clear();
            command.CommandText = "SELECT name,CASE WHEN typeof(type)='text' AND length(CAST(type AS BLOB))<=16 THEN type ELSE NULL END," +
                "hidden,typeof(name),length(CAST(name AS BLOB)) FROM pragma_table_xinfo('local_tasks') ORDER BY cid LIMIT 26;";
            var schema = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), context.Physical).ConfigureAwait(false);
            await using var schemaOwner = new TaskPhysicalRetirement<SqliteDataReader>(schema, context.Physical);
            try
            {
                var count = 0;
                while (await schema.ReadAsync(token).ConfigureAwait(false))
                {
                    if (count >= columns.Length || schema.GetString(3) != "text" || schema.GetInt64(4) is < 1 or > 128 ||
                        schema.GetString(0) != columns[count++] || schema.IsDBNull(1) || schema.GetString(1) != "TEXT" || schema.GetInt64(2) != 0)
                        throw new TaskSqlOwnershipException();
                }
                if (count is not (23 or 24 or 25) || (count == 25) != hasLists) throw new TaskSqlOwnershipException();
                columns = columns.Take(count).ToArray(); // Observe old receipts without mutating their source database.
            }
            catch (Exception error) { schemaOwner.RecordBodyFailure(error); context.RecordBody(error); throw; }
            await schemaOwner.DisposeAsync().ConfigureAwait(false);
            command.CommandText = "PRAGMA user_version;";
            var userVersion = Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (userVersion is not (0 or SqliteLocalTaskStore.CurrentTaskMigrationVersion))
                throw new TaskSqlOwnershipException();
            command.CommandText = "PRAGMA encoding;";
            var encoding = Convert.ToString(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) switch
            { "UTF-8" => (Encoding)new UTF8Encoding(false, true), "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true), _ => throw new TaskSqlOwnershipException() };
            command.CommandText = "SELECT count(*) FROM pragma_table_info('local_tasks_fts') WHERE " +
                "(cid=0 AND name='task_id') OR (cid=1 AND name='title') OR (cid=2 AND name='notes') OR " +
                "(cid=3 AND name='source_subject') OR (cid=4 AND name='source_sender');";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 5)
                throw new TaskSqlOwnershipException();
            command.CommandText = "SELECT count(*) FROM pragma_table_info('local_tasks_fts');";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 5)
                throw new TaskSqlOwnershipException();
            command.CommandText = "SELECT count(*) FROM pragma_index_list('local_tasks') WHERE name=$index AND [unique]=1 AND partial=1;";
            command.Parameters.AddWithValue("$index", LocalTaskReferenceIdentity.IncarnationIndex);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 1)
                throw new TaskSqlOwnershipException();
            command.Parameters.Clear();
            var bounds = new[] { 148,2000,32000,64,144,144,144,0,144,0,0,0,0,64,0,0,0,0,0,0,0,0,80,24,168 };
            foreach (var map in precommit.Maps)
            {
                context.Require(); command.Parameters.Clear(); command.Parameters.AddWithValue("$id", map.Correspondence.Target.TaskId);
                command.CommandText = "SELECT " + string.Join(",",columns.Select(c => "CAST(" + c + " AS BLOB)")) + "," +
                    string.Join(",", columns.Select(c => "typeof(" + c + "),length(CAST(" + c + " AS BLOB)),instr(" + c + ",char(0))")) +
                    " FROM local_tasks WHERE id=$id COLLATE BINARY LIMIT 2;";
                var row = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), context.Physical).ConfigureAwait(false);
                await using var rowOwner = new TaskPhysicalRetirement<SqliteDataReader>(row, context.Physical);
                string?[]? values = null;
                try
                {
                    if (!await row.ReadAsync(token).ConfigureAwait(false)) return SupportedRestoreTaskCurrentContent.Changed;
                    if (row.FieldCount != columns.Length * 4) throw new TaskSqlOwnershipException();
                    values = new string?[columns.Length];
                    for (var i = 0; i < values.Length; i++)
                    {
                        var shape = columns.Length + i * 3;
                        if (row.IsDBNull(i)) { if (row.GetString(shape) != "null") throw new TaskSqlOwnershipException(); continue; }
                        if (bounds[i] == 0) return SupportedRestoreTaskCurrentContent.Changed;
                        if (row.GetString(shape) != "text" || row.GetInt64(shape + 1) > bounds[i] || row.GetInt64(shape + 2) != 0)
                            throw new TaskSqlOwnershipException();
                        values[i] = ReadOriginalOutcomeText(context, row, i, shape + 1, bounds[i], encoding);
                    }
                    if (await row.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
                }
                catch (Exception error) { rowOwner.RecordBodyFailure(error); context.RecordBody(error); throw; }
                await rowOwner.DisposeAsync().ConfigureAwait(false);
                var canonical = TaskRestoreOutcomeCodec.CanonicalPhysicalValues(values ?? throw new TaskSqlOwnershipException());
                string digest;
                try { digest = SupportedRestoreTaskOutcomeResource.HashOwnedBytes(canonical, context.Physical); }
                finally { CryptographicOperations.ZeroMemory(canonical); }
                if (digest != map.PhysicalContentSha256 || values![22] != map.Correspondence.Target.Incarnation.ToString(CultureInfo.InvariantCulture))
                    return SupportedRestoreTaskCurrentContent.Changed;
                command.CommandText = "SELECT CAST(title AS BLOB),CAST(notes AS BLOB),source_subject,source_sender,typeof(title),length(CAST(title AS BLOB))," +
                    "typeof(notes),length(CAST(notes AS BLOB)) FROM local_tasks_fts WHERE task_id=$id COLLATE BINARY LIMIT 2;";
                var fts = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), context.Physical).ConfigureAwait(false);
                await using var ftsOwner = new TaskPhysicalRetirement<SqliteDataReader>(fts, context.Physical);
                try
                {
                    if (!await fts.ReadAsync(token).ConfigureAwait(false) || fts.GetString(4) != "text" || fts.GetInt64(5) > 2000 ||
                        fts.GetString(6) != "text" || fts.GetInt64(7) > 32000) throw new TaskSqlOwnershipException();
                    if (ReadOriginalOutcomeText(context, fts, 0, 5, 2000, encoding) != values[1] || ReadOriginalOutcomeText(context, fts, 1, 7, 32000, encoding) != values[2] || !fts.IsDBNull(2) || !fts.IsDBNull(3))
                        return SupportedRestoreTaskCurrentContent.Changed;
                    if (await fts.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
                }
                catch (Exception error) { ftsOwner.RecordBodyFailure(error); context.RecordBody(error); throw; }
                await ftsOwner.DisposeAsync().ConfigureAwait(false);
            }
            if (hasLists)
                return await CompareOriginalRestoreListsAsync(connection, transaction, context, precommit, encoding, token).ConfigureAwait(false);
            context.Require(); return SupportedRestoreTaskCurrentContent.Exact;
        }
        catch (Exception error) { owner.RecordBodyFailure(error); context.RecordBody(error); throw; }
    }
    private static async Task<SupportedRestoreTaskCurrentContent> CompareOriginalRestoreListsAsync(SqliteConnection connection,
        SqliteTransaction transaction, TaskExistingReadContext context, SupportedRestoreTaskOutcomeRecord precommit,
        Encoding encoding, CancellationToken token)
    {
        var command = CreateOriginalOutcomeReadCommand(connection, transaction, context, "SELECT count(*) FROM local_task_lists;");
        await using var owner = new TaskPhysicalRetirement<SqliteCommand>(command, context.Physical);
        try
        {
            if (Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != precommit.ListMaps.Count)
                return SupportedRestoreTaskCurrentContent.Changed;
            command.CommandText = "SELECT CASE WHEN typeof(name)='text' AND length(CAST(name AS BLOB))<=64 AND instr(name,char(0))=0 THEN name ELSE NULL END," +
                "CASE WHEN typeof(type)='text' AND length(CAST(type AS BLOB))<=16 AND instr(type,char(0))=0 THEN type ELSE NULL END," +
                "hidden,[notnull] FROM pragma_table_xinfo('local_task_lists') ORDER BY cid LIMIT 6;";
            var schema = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), context.Physical).ConfigureAwait(false);
            await using var schemaOwner = new TaskPhysicalRetirement<SqliteDataReader>(schema, context.Physical);
            try
            {
                var count = 0;
                while (await schema.ReadAsync(token).ConfigureAwait(false))
                {
                    if (count >= LocalTaskListPolicy.StorageColumns.Count || schema.IsDBNull(0) || schema.IsDBNull(1) ||
                        schema.GetString(0) != LocalTaskListPolicy.StorageColumns[count] ||
                        !schema.GetString(1).Equals(LocalTaskListPolicy.StorageType(LocalTaskListPolicy.StorageColumns[count]), StringComparison.OrdinalIgnoreCase) ||
                        schema.GetInt64(2) != 0 || schema.GetInt64(3) != 1) throw new TaskSqlOwnershipException();
                    count++;
                }
                if (count != LocalTaskListPolicy.StorageColumns.Count) throw new TaskSqlOwnershipException();
            }
            catch (Exception error) { schemaOwner.RecordBodyFailure(error); context.RecordBody(error); throw; }
            await schemaOwner.DisposeAsync().ConfigureAwait(false);
            command.CommandText = "SELECT count(*) FROM pragma_index_list('local_task_lists') WHERE name='ux_local_task_lists_name' AND [unique]=1 AND partial=0;";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 1)
                throw new TaskSqlOwnershipException();
            var fields = LocalTaskListPolicy.StorageColumns.Take(4).ToArray();
            var bounds = new[] { 168, 2000, 144, 144 };
            foreach (var map in precommit.ListMaps)
            {
                context.Require(); command.Parameters.Clear(); command.Parameters.AddWithValue("$id", map.Correspondence.TargetId);
                command.CommandText = "SELECT " + string.Join(",", fields.Select(c => "CAST(" + c + " AS BLOB)")) + ",revision," +
                    string.Join(",", fields.Select(c => "typeof(" + c + "),length(CAST(" + c + " AS BLOB)),instr(" + c + ",char(0))")) +
                    " FROM local_task_lists WHERE id=$id COLLATE BINARY LIMIT 2;";
                var row = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), context.Physical).ConfigureAwait(false);
                await using var rowOwner = new TaskPhysicalRetirement<SqliteDataReader>(row, context.Physical);
                string?[]? values = null;
                try
                {
                    if (!await row.ReadAsync(token).ConfigureAwait(false)) return SupportedRestoreTaskCurrentContent.Changed;
                    if (row.FieldCount != 17 || row.GetFieldType(4) != typeof(long)) throw new TaskSqlOwnershipException();
                    if (row.GetInt64(4) != map.Correspondence.TargetRevision) return SupportedRestoreTaskCurrentContent.Changed;
                    values = new string?[5]; values[4] = row.GetInt64(4).ToString(CultureInfo.InvariantCulture);
                    for (var i = 0; i < fields.Length; i++)
                    {
                        var shape = 5 + i * 3;
                        if (row.GetString(shape) != "text" || row.GetInt64(shape + 1) > bounds[i] || row.GetInt64(shape + 2) != 0)
                            throw new TaskSqlOwnershipException();
                        values[i] = ReadOriginalOutcomeText(context, row, i, shape + 1, bounds[i], encoding);
                    }
                    if (await row.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
                }
                catch (Exception error) { rowOwner.RecordBodyFailure(error); context.RecordBody(error); throw; }
                await rowOwner.DisposeAsync().ConfigureAwait(false);
                var canonical = TaskRestoreOutcomeCodec.CanonicalPhysicalListValues(values ?? throw new TaskSqlOwnershipException());
                string digest;
                try { digest = SupportedRestoreTaskOutcomeResource.HashOwnedBytes(canonical, context.Physical); }
                finally { CryptographicOperations.ZeroMemory(canonical); }
                if (digest != map.PhysicalContentSha256) return SupportedRestoreTaskCurrentContent.Changed;
            }
            context.Require(); return SupportedRestoreTaskCurrentContent.Exact;
        }
        catch (Exception error) { owner.RecordBodyFailure(error); context.RecordBody(error); throw; }
    }
    private static string ReadOriginalOutcomeText(TaskExistingReadContext context, SqliteDataReader actual, int ordinal,
        int lengthOrdinal, long maximumBytes, Encoding encoding)
    {
        context.Require();
        if (!TryReadTaskSqlRawLength(actual, ordinal, lengthOrdinal, out var length)) throw new TaskSqlOwnershipException();
        if (length < 0 || length > maximumBytes) throw new TaskSqlOwnershipException();
        var input = ProfilePhysicalResourceScope<TaskSqlRawInput>.Create(static () => new TaskSqlRawInput(), context.Physical);
        Exception? first = null;
        try
        {
            var bytes = input.Value.Bytes = actual.GetFieldValue<byte[]>(ordinal);
            if (bytes.LongLength != length) throw new TaskSqlOwnershipException();
            var value = encoding.GetString(bytes);
            if (value.Contains('\0')) throw new TaskSqlOwnershipException();
            return value;
        }
        catch (Exception error)
        {
            first = error; context.RecordBody(error); input.RecordBodyFailure(error); throw;
        }
        finally
        {
            try { input.Dispose(); }
            catch (Exception error) { context.RecordRetirement(error); if (first is null) throw; }
        }
    }
}
