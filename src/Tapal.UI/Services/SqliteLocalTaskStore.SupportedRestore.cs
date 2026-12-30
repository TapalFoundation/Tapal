using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    private static readonly AsyncLocal<RestoreTaskExecution?> RestoreTaskCurrent = new();
    private sealed record RestoreTaskExecution(OriginalRestoreTaskTarget Target, ProfilePhysicalResourceLoan Physical);
    private static ProfilePhysicalResourceLoan? TaskActualPhysical =>
        TaskMutationCurrent.Value?.Physical ?? RestoreTaskCurrent.Value?.Physical;
    private static void RecordRestoreTaskBody(Exception error) => RestoreTaskCurrent.Value?.Target.RecordBody(error);
    private static void RecordRestoreTaskRetirement(Exception error) => RestoreTaskCurrent.Value?.Target.RecordRetirement(error);

    // Trusted composition transfers the actual selected store and genuine root
    // producer/physical callbacks. No configured ordinary writer is impersonated.
    public ISupportedRestoreLocalTaskTarget CreateSupportedRestoreLocalTarget(
        ProfilePhysicalResourceLoan actualRootPhysical, Func<ProfilePhysicalResourceLoan> actualProducerPhysical,
        Action requireCurrent, Action requireConfirmedHigherRetirement, Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        ArgumentNullException.ThrowIfNull(actualRootPhysical); ArgumentNullException.ThrowIfNull(actualProducerPhysical);
        ArgumentNullException.ThrowIfNull(requireCurrent); ArgumentNullException.ThrowIfNull(requireConfirmedHigherRetirement);
        ArgumentNullException.ThrowIfNull(recordBody);
        ArgumentNullException.ThrowIfNull(recordRetirement); requireCurrent();
        lock (taskProfileGate)
        {
            if (taskProfileParticipant is not null || taskProfileWorkStarted || initialized)
                throw new InvalidOperationException("The original selected Task target is not fresh.");
            taskProfileWorkStarted = true;
            return new OriginalRestoreTaskTarget(this, actualRootPhysical, actualProducerPhysical,
                requireCurrent, requireConfirmedHigherRetirement, recordBody, recordRetirement);
        }
    }
    private static IProfileMutationExecution EnterRestoreTaskDatabaseExecution(ProfileOwnedDatabaseLease lease)
    {
        var previous = RestoreTaskCurrent.Value ?? throw new TaskSqlOwnershipException();
        previous.Target.RequireCurrent();
        var actual = lease.EnterExecution();
        try
        {
            var physical = ProfileMutationDomain.CurrentPhysicalResources ?? throw new TaskSqlOwnershipException();
            if (ReferenceEquals(physical, previous.Physical)) throw new TaskSqlOwnershipException();
            var owned = new RestoreTaskDatabaseExecution(actual, previous);
            RestoreTaskCurrent.Value = new(previous.Target, physical);
            previous.Target.AdoptActualChildPhysical(physical);
            return owned;
        }
        catch (Exception first)
        {
            previous.Target.RecordBody(first);
            try { actual.Dispose(); } catch (Exception error) { previous.Target.RecordRetirement(error); }
            ExceptionDispatchInfo.Capture(first).Throw(); throw;
        }
    }
    private sealed class RestoreTaskDatabaseExecution(IProfileMutationExecution actual,
        RestoreTaskExecution previous) : IProfileMutationExecution
    {
        private int live = 1;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref live, 0) == 0) return;
            try { actual.Dispose(); }
            catch (Exception error) { previous.Target.RecordRetirement(error); throw; }
            finally { RestoreTaskCurrent.Value = previous; }
        }
    }

    private sealed class OriginalRestoreTaskTarget : ISupportedRestoreLocalTaskTarget
    {
        private readonly SqliteLocalTaskStore store;
        private readonly ProfilePhysicalResourceLoan rootPhysical;
        private readonly Func<ProfilePhysicalResourceLoan> actualProducerPhysical;
        private readonly Action requireCurrent, requireConfirmedHigherRetirement;
        private readonly Action<Exception> recordBody, recordRetirement;
        private readonly object gate = new();
        private Task? producer, close;
        private TaskCompletionSource? physicalCompletion;
        private ProfilePhysicalResourceLoan? childPhysical;
        private Exception? bodyFailure, retirementFailure;
        private SupportedRestoreTaskCommitObservation? unknown, committed;
        private SupportedRestoreTaskOutcomeResource? outcome;
        public SupportedRestoreFileEffectObservation PhysicalUncertainty { get; } =
            new(new IOException("The original Task outcome filesystem effects remain unconfirmed."));
        private int commitState;
        private bool closing;
        internal OriginalRestoreTaskTarget(SqliteLocalTaskStore store, ProfilePhysicalResourceLoan actualRootPhysical,
            Func<ProfilePhysicalResourceLoan> actualProducerPhysical, Action requireCurrent,
            Action requireConfirmedHigherRetirement, Action<Exception> recordBody, Action<Exception> recordRetirement)
        { this.store = store; rootPhysical = actualRootPhysical; this.actualProducerPhysical = actualProducerPhysical;
            this.requireCurrent = requireCurrent; this.requireConfirmedHigherRetirement = requireConfirmedHigherRetirement;
            this.recordBody = recordBody; this.recordRetirement = recordRetirement; }
        internal bool OwnsStore(SqliteLocalTaskStore exact) => ReferenceEquals(store, exact);
        internal void RequireCurrent()
        {
            requireCurrent();
            if (closing || bodyFailure is not null || retirementFailure is not null || rootPhysical.FirstRetirementFailure is not null)
                throw new TaskSqlOwnershipException();
        }
        internal void AdoptActualChildPhysical(ProfilePhysicalResourceLoan actual)
        { if (childPhysical is not null) throw new TaskSqlOwnershipException(); childPhysical = actual; }
        internal void RecordBody(Exception error)
        { lock (gate) bodyFailure ??= error; try { recordBody(error); } catch { /* retained first A */ } }
        internal void RecordRetirement(Exception error)
        { lock (gate) retirementFailure ??= error; try { recordRetirement(error); } catch { /* retained physical B */ } }
        public SupportedRestoreTaskCommitObservation? ActualCommitObservation => Volatile.Read(ref commitState) switch
        { 2 => committed, 1 => unknown, _ => null };
        public Task? ActualPhysicalSettlement => physicalCompletion?.Task;
        public SupportedRestoreTaskDurableObservation? ActualDurableOutcome => outcome?.ActualObservation;
        public Task ImportOnceAsync(SupportedRestoreTaskCarrier carrier, SupportedRestoreTaskOutcomeBorrow originalOutcome,
            Func<Func<ProfileTransferTaskSqlRow, CancellationToken, Task>, CancellationToken, Task> consumeOriginalRows,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(carrier); ArgumentNullException.ThrowIfNull(consumeOriginalRows);
            if (originalOutcome.OriginalOperation is not SupportedRestoreTaskOutcomeResource actualOutcome)
                throw new TaskSqlOwnershipException();
            actualOutcome.RequireAdmitted(this, carrier, store.databasePath);
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested(); RequireCurrent();
                if (producer is not null || carrier.TaskRows < 0 || carrier.ListRows < 0 || carrier.ContentRows is <= 0 or > int.MaxValue ||
                    carrier.ReceiverBytes != TaskRestoreProjection.ReceiverCharge(carrier.TaskRows, carrier.ListRows)) throw new TaskSqlOwnershipException();
                outcome = actualOutcome; // strong actual child BEFORE producer/native/key factories
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                physicalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                producer = RunActualAsync(start.Task, carrier, consumeOriginalRows, cancellationToken);
                start.TrySetResult(); return producer;
            }
        }
        private async Task RunActualAsync(Task start, SupportedRestoreTaskCarrier carrier,
            Func<Func<ProfileTransferTaskSqlRow, CancellationToken, Task>, CancellationToken, Task> consumeOriginalRows,
            CancellationToken token)
        {
            await start.ConfigureAwait(false);
            var previous = RestoreTaskCurrent.Value;
            TaskDatabaseLease? lifecycle = null; IProfileMutationExecution? execution = null;
            SqliteConnection? connection = null; SqliteTransaction? transaction = null;
            Exception? first = null;
            try
            {
                RequireCurrent();
                var parentPhysical = actualProducerPhysical();
                if (!ReferenceEquals(parentPhysical, ProfileMutationDomain.CurrentPhysicalResources)) throw new TaskSqlOwnershipException();
                RestoreTaskCurrent.Value = new(this, parentPhysical);
                // The original Task lease is retained before its actual root
                // lifecycle/native factory; its execution supplies the real
                // child physical loan used by all existing Task helpers.
                lifecycle = await store.AcquireTaskDatabaseLeaseAsync(token).ConfigureAwait(false);
                execution = lifecycle.EnterExecution();
                RequireCurrent();
                store.RequireFreshRestoreTaskFiles();
                await store.InitializeAsync(token).ConfigureAwait(false);
                RequireCurrent();
                connection = await store.OpenConnectionAsync(token).ConfigureAwait(false);
                transaction = await CreateTaskPhysicalAsync(async () =>
                    (SqliteTransaction)await connection.BeginTransactionAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
                var originalIdentity = await ReadTaskIdentityAsync(connection, transaction, token).ConfigureAwait(false);
                if (originalIdentity.LastIncarnation != 0 || await CountOriginalRestoreTasksAsync(connection, transaction, token).ConfigureAwait(false) != 0 ||
                    await CountOriginalRestoreTasksAsync(connection, transaction, token, lists: true).ConfigureAwait(false) != 0)
                    throw new TaskSqlOwnershipException();
                await outcome!.BeginAsync(store.platformServices.SecretStore, childPhysical ?? throw new TaskSqlOwnershipException(),
                    originalIdentity.StoreIncarnationId, originalIdentity.LastIncarnation, token).ConfigureAwait(false);
                RequireCurrent();
                var targets = new SupportedRestoreTaskCorrespondence[checked((int)carrier.TaskRows)];
                var maps = new SupportedRestoreTaskOutcomeMap[targets.Length];
                var mapView = Array.AsReadOnly(maps);
                var view = Array.AsReadOnly(targets);
                var listTargets = new SupportedRestoreTaskListCorrespondence[checked((int)carrier.ListRows)];
                var listMaps = new SupportedRestoreTaskListOutcomeMap[listTargets.Length];
                var listMapView = Array.AsReadOnly(listMaps); var listView = Array.AsReadOnly(listTargets);
                var listIds = new Dictionary<string, string>(listTargets.Length, StringComparer.Ordinal);
                // Both receipts are allocated before commit. Publishing the
                // known result below is only a volatile scalar store.
                unknown = new(carrier, SupportedRestoreTaskCommitState.Unknown, view) { ListCorrespondence = listView };
                committed = new(carrier, SupportedRestoreTaskCommitState.Committed, view) { ListCorrespondence = listView };
                long rows = 0, lists = 0;
                await consumeOriginalRows(async (row, cancellation) =>
                {
                    RequireCurrent();
                    if (row.Table == "local_task_lists")
                    {
                        if (row.SourceRowOrdinal != lists || lists >= listTargets.Length || !TaskRestoreProjection.IsOrdinaryListRow(row))
                            throw new TaskSqlOwnershipException();
                        var listId = LocalTaskListPolicy.IdPrefix + Guid.NewGuid().ToString("N");
                        await RequireFreshTaskIdAsync(connection, transaction, listId, cancellation, lists: true).ConfigureAwait(false);
                        RequireCurrent();
                        var list = TaskRestoreProjection.CreateFreshListContent(row, listId, originalIdentity.StoreIncarnationId);
                        var originalId = TaskRestoreProjection.CopyOriginalListId(row);
                        if (!listIds.TryAdd(originalId, listId)) throw new TaskSqlOwnershipException();
                        listTargets[checked((int)lists)] = new(row.SourcePageOrdinal, row.SourceRowOrdinal, row.SourceRowId,
                            originalId, list.Id, originalIdentity.StoreIncarnationId, list.Revision);
                        await UpsertTaskListAsync(connection, transaction, list, cancellation).ConfigureAwait(false);
                        RequireCurrent();
                        var listCanonical = await RequireExactRestoreListReadbackAsync(connection, transaction, list, cancellation).ConfigureAwait(false);
                        listMaps[checked((int)lists)] = new(listTargets[checked((int)lists)], outcome.HashCanonicalPhysical(listCanonical));
                        RequireCurrent(); lists++; return;
                    }
                    if (row.SourceRowOrdinal != rows || rows >= targets.Length || !TaskRestoreProjection.IsOrdinaryLocalRow(row))
                        throw new TaskSqlOwnershipException();
                    var id = "task-" + Guid.NewGuid().ToString("N");
                    await RequireFreshTaskIdAsync(connection, transaction, id, cancellation).ConfigureAwait(false);
                    RequireCurrent();
                    var identity = await AllocateTaskIdentityAsync(connection, transaction, cancellation).ConfigureAwait(false);
                    var target = identity.Assign(TaskRestoreProjection.CreateFreshContent(row, id, originalId =>
                        listIds.TryGetValue(originalId, out var freshId) ? freshId : throw new TaskSqlOwnershipException()));
                    var reference = LocalTaskReferenceIdentity.TryCapture(target) ?? throw new TaskSqlOwnershipException();
                    targets[checked((int)rows)] = new(row.SourcePageOrdinal, row.SourceRowOrdinal, row.SourceRowId,
                        TaskRestoreProjection.CopyOriginalId(row), reference, SupportedRestoreTaskSourceLifetime.Unavailable);
                    await UpsertAsync(connection, transaction, target, cancellation).ConfigureAwait(false);
                    RequireCurrent();
                    var canonical = await RequireExactRestoreTaskReadbackAsync(connection, transaction, target, cancellation).ConfigureAwait(false);
                    var digest = outcome.HashCanonicalPhysical(canonical);
                    maps[checked((int)rows)] = new(targets[checked((int)rows)], digest);
                    RequireCurrent(); rows++;
                }, token).ConfigureAwait(false);
                RequireCurrent();
                if (rows != carrier.TaskRows || lists != carrier.ListRows) throw new TaskSqlOwnershipException();
                var finalIdentity = await ReadTaskIdentityAsync(connection, transaction, token).ConfigureAwait(false);
                if (finalIdentity.StoreIncarnationId != originalIdentity.StoreIncarnationId || finalIdentity.LastIncarnation != rows)
                    throw new TaskSqlOwnershipException();
                await outcome.PrepareAcknowledgementAsync(mapView, listMapView, finalIdentity.LastIncarnation, token).ConfigureAwait(false);
                RequireCurrent();
                Volatile.Write(ref commitState, 1); // actual commit about to be invoked; uncertainty retained
                await transaction.CommitAsync(token).ConfigureAwait(false);
                Volatile.Write(ref commitState, 2); // before callback, permission change, source reset or native retirement
                outcome.ObserveOriginalCommitReturned(); // scalar only; actual original commit return
                await outcome.PublishAcknowledgementAsync(token).ConfigureAwait(false);
                store.RestrictDatabasePermissions();
            }
            catch (Exception error)
            {
                RecordBody(error);
                // An original acquisition owner may already retain body A
                // before outward retirement B. Preserve that earliest body.
                lock (gate) first = bodyFailure ?? error;
            }
            finally
            {
                // Independent original closes retain physical failure and all
                // actual handles. Neither main rollback nor close relabels commit.
                if (outcome is not null) try { await outcome.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (transaction is not null) try { await RetireTaskMutationPhysicalAsync(transaction).ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (connection is not null)
                    try { await RetireTaskMutationPhysicalAsync(connection).ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (execution is not null) try { execution.Dispose(); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (PhysicalUncertainty.Actual == SupportedRestoreFileEffectUncertainty.None && lifecycle is not null)
                    try { await RetireTaskMutationPhysicalAsync(lifecycle).ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                RestoreTaskCurrent.Value = previous;
                if (childPhysical?.FirstRetirementFailure is { } childFailure) RecordRetirement(childFailure);
                // A failed original lower acquisition may retain physical B in
                // the root before returning any lease. Observe that actual
                // debt without ancestor close, wait, admission or new receipt.
                if (PhysicalUncertainty.Actual == SupportedRestoreFileEffectUncertainty.None)
                    try { requireConfirmedHigherRetirement(); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (retirementFailure is { } retirement) physicalCompletion!.TrySetException(retirement);
                else if (PhysicalUncertainty.Actual != SupportedRestoreFileEffectUncertainty.None)
                    physicalCompletion!.TrySetException(PhysicalUncertainty.Refusal);
                else physicalCompletion!.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public ValueTask DisposeAsync()
        {
            // Target close is called only after its original import producer
            // joined. It does not close/wait for a root or source ancestor.
            lock (gate) return new(close ??= CloseActualAsync());
        }
        private async Task CloseActualAsync()
        {
            closing = true;
            if (producer is { } actual)
                try { await actual.ConfigureAwait(false); } catch { /* Original body A stays retained, never relabelled physical B. */ }
            if (physicalCompletion is { } physical) await physical.Task.ConfigureAwait(false);
        }
    }
    private void RequireFreshRestoreTaskFiles()
    {
        var directory = Path.GetDirectoryName(databasePath)!;
        var inspected = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (++inspected > MaximumTaskStorageSiblingEntries) throw new TaskSqlOwnershipException();
            var name = Path.GetFileName(entry);
            if (name.Equals("local-tasks.db", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local-tasks.db-wal", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local-tasks.db-shm", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local-tasks.db-journal", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local-tasks.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local-tasks.json.backup", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local-tasks.json.lock", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(SupportedRestoreTaskOutcomeResource.IntentLeaf, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(SupportedRestoreTaskOutcomeResource.PrecommitLeaf, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(SupportedRestoreTaskOutcomeResource.AckLeaf, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(".task-restore.", StringComparison.OrdinalIgnoreCase)) throw new TaskSqlOwnershipException();
        }
    }
    private static async Task RequireFreshTaskIdAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, CancellationToken token, bool lists = false)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var owner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = lists ? "SELECT count(*) FROM local_task_lists WHERE id COLLATE TAPAL_TASK_ID_NOCASE = $id;" :
                "SELECT count(*) FROM local_tasks WHERE id COLLATE TAPAL_TASK_ID_NOCASE = $id;";
            command.Parameters.AddWithValue("$id", id);
            if (Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
                throw new TaskSqlOwnershipException();
        }
        catch (Exception error) { owner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
    }
    private static async Task<long> CountOriginalRestoreTasksAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token, bool lists = false)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var owner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction; command.CommandText = lists ? "SELECT count(*) FROM local_task_lists;" : "SELECT count(*) FROM local_tasks;";
            return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        catch (Exception error) { owner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
    }
    private static async Task<byte[]> RequireExactRestoreListReadbackAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalTaskList expected, CancellationToken token)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var owner = RetainTaskPhysical(command); byte[]? canonical = null;
        try
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id,name,created_at_utc,updated_at_utc,revision FROM local_task_lists WHERE id=$id COLLATE BINARY;";
            command.Parameters.AddWithValue("$id", expected.Id);
            var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token)).ConfigureAwait(false);
            await using var readerOwner = RetainTaskPhysical(reader);
            try
            {
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.FieldCount != 5 ||
                    reader.GetString(0) != expected.Id || reader.GetString(1) != expected.Name ||
                    reader.GetString(2) != FormatInstant(expected.CreatedAtUtc) || reader.GetString(3) != FormatInstant(expected.UpdatedAtUtc) ||
                    reader.GetInt64(4) != expected.Revision) throw new TaskSqlOwnershipException();
                var values = new string?[] { reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt64(4).ToString(CultureInfo.InvariantCulture) };
                canonical = TaskRestoreOutcomeCodec.CanonicalPhysicalListValues(values);
                if (await reader.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
            }
            catch (Exception error) { readerOwner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
            await readerOwner.DisposeAsync().ConfigureAwait(false); await owner.DisposeAsync().ConfigureAwait(false);
            var actual = canonical ?? throw new TaskSqlOwnershipException(); canonical = null; return actual;
        }
        catch (Exception error) { owner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
        finally { if (canonical is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(canonical); }
    }
    private static async Task<byte[]> RequireExactRestoreTaskReadbackAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalTaskItem expected, CancellationToken token)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var owner = RetainTaskPhysical(command);
        byte[]? canonical = null;
        try
        {
            command.Transaction = transaction;
            command.CommandText = $"SELECT {TaskColumns()} FROM local_tasks WHERE id = $id COLLATE BINARY;";
            command.Parameters.AddWithValue("$id", expected.Id);
            var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token)).ConfigureAwait(false);
            await using var readerOwner = RetainTaskPhysical(reader);
            try
            {
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.FieldCount != 27 ||
                    reader.GetString(0) != expected.Id || reader.GetString(1) != expected.Title || reader.GetString(2) != expected.Notes ||
                    reader.GetString(3) != expected.Status.ToString() || reader.GetString(4) != FormatInstant(expected.CreatedAtUtc) ||
                    reader.GetString(5) != FormatInstant(expected.UpdatedAtUtc) ||
                    ReadString(reader, 6) != (expected.DueAtUtc is { } due ? FormatInstant(due) : null) ||
                    ReadString(reader, 8) != (expected.CompletedAtUtc is { } completedAt ? FormatInstant(completedAt) : null) ||
                    reader.GetString(13) != TaskWritebackReviewState.LocalOnly.ToString() ||
                    reader.GetString(22) != expected.TaskIncarnation!.Value.ToString(CultureInfo.InvariantCulture) ||
                    reader.GetString(25) != expected.TaskStoreIncarnationId ||
                    LocalTaskIdentityState.ParseIncarnation(reader.GetString(26)) != expected.TaskIncarnation.Value ||
                    reader.GetString(23) != expected.Priority.ToString() || ReadString(reader, 24) != expected.ListId)
                    throw new TaskSqlOwnershipException();
                for (var i = 7; i < 22; i++) if (i != 8 && i != 13 && !reader.IsDBNull(i)) throw new TaskSqlOwnershipException();
                var exactValues = new string?[25];
                for (var i = 0; i < exactValues.Length; i++)
                {
                    if (reader.IsDBNull(i)) continue;
                    if (reader.GetFieldType(i) != typeof(string)) throw new TaskSqlOwnershipException();
                    exactValues[i] = reader.GetString(i);
                }
                canonical = TaskRestoreOutcomeCodec.CanonicalPhysicalValues(exactValues);
                if (await reader.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
            }
            catch (Exception error) { readerOwner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
            // Cached original reader retirement completes before this same
            // command starts its FTS reader. Final await-using joins that exact
            // cached close rather than repeating a raw native dispose.
            await readerOwner.DisposeAsync().ConfigureAwait(false);
            command.Parameters.Clear(); command.Parameters.AddWithValue("$id", expected.Id);
            command.CommandText = "SELECT task_id,title,notes,source_subject,source_sender FROM local_tasks_fts WHERE task_id=$id;";
            var fts = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token)).ConfigureAwait(false);
            await using var ftsOwner = RetainTaskPhysical(fts);
            try
            {
                if (!await fts.ReadAsync(token).ConfigureAwait(false) || fts.FieldCount != 5 || fts.GetString(0) != expected.Id ||
                    fts.GetString(1) != expected.Title || fts.GetString(2) != expected.Notes || !fts.IsDBNull(3) || !fts.IsDBNull(4) ||
                    await fts.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlOwnershipException();
            }
            catch (Exception error) { ftsOwner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
            // Complete both exact cached native closes before handing off the
            // buffer. The implicit scopes only join these same close promises.
            await ftsOwner.DisposeAsync().ConfigureAwait(false);
            await owner.DisposeAsync().ConfigureAwait(false);
            var actual = canonical ?? throw new TaskSqlOwnershipException(); canonical = null; return actual;
        }
        catch (Exception error) { owner.RecordBodyFailure(error); RecordTaskMutationBodyFailure(error); throw; }
        finally { if (canonical is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(canonical); }
    }
}
