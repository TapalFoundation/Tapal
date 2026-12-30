using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    private readonly object taskProfileGate = new();
    private IProfileMutationParticipant? taskProfileParticipant;
    private bool taskProfileWorkStarted;
    private static readonly AsyncLocal<TaskMutationExecution?> TaskMutationCurrent = new();

    private Task<T> RunTaskProfileWriterAsync<T>(Func<Task<T>> producer, CancellationToken token)
    {
        var participant = ObserveTaskProfileParticipant();
        if (participant is null) return RunUnconfiguredTaskProducerAsync(producer);
        ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
        // Reserve only memory custody before publishing an actual writer intent.
        // Allocation failure must not leave an inactive ticket in the domain.
        IProfileMutationWriter? actualWriter = null;
        var physical = new ProfilePhysicalResourceLoan(error => actualWriter?.RecordRetirementFailure(error));
        actualWriter = participant.ReserveWriter();
        try
        {
            actualWriter.RetainPhysicalOwner(physical);
            return RunOwnedTaskProfileWriterAsync(actualWriter, physical, producer, token);
        }
        catch (Exception original)
        {
            actualWriter.RecordBodyFailure(original);
            // No producer can be synchronously waited here. If startup already
            // admitted one, exact abandonment refuses and preserves its custody.
            try { actualWriter.AbandonSynchronous(); }
            catch (Exception retirement) { actualWriter.RecordRetirementFailure(retirement); }
            ExceptionDispatchInfo.Capture(original).Throw(); throw;
        }
    }

    private static async Task<T> RunUnconfiguredTaskProducerAsync<T>(Func<Task<T>> producer)
    {
        var previous = TaskMutationCurrent.Value; TaskMutationCurrent.Value = null;
        try { return await producer().ConfigureAwait(false); }
        finally { TaskMutationCurrent.Value = previous; }
    }

    private Task RunTaskProfileWriterAsync(Func<Task> producer, CancellationToken token) =>
        RunTaskProfileWriterAsync(async () => { await producer().ConfigureAwait(false); return true; }, token);

    private async Task<T> RunOwnedTaskProfileWriterAsync<T>(IProfileMutationWriter writer,
        ProfilePhysicalResourceLoan physical, Func<Task<T>> producer, CancellationToken token)
    {
        T result = default!; Exception? currentFailure = null;
        try
        {
            await writer.ActivateAsync(token).ConfigureAwait(false);
            result = await writer.RunRetainedAsync(async () =>
            {
                var previous = TaskMutationCurrent.Value;
                TaskMutationCurrent.Value = new(writer, physical);
                try { return await producer().ConfigureAwait(false); }
                catch (Exception error) { writer.RecordBodyFailure(error); throw; }
                finally { TaskMutationCurrent.Value = previous; }
            }, token).ConfigureAwait(false);
        }
        catch (Exception error) { currentFailure = error; writer.RecordBodyFailure(error); }
        // The real producer is joined before its physical debt or ticket can
        // settle. A failed close retains this loan through the domain registry.
        try { await physical.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { currentFailure ??= error; }
        try { await writer.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { currentFailure ??= error; }
        if (currentFailure is not null) ExceptionDispatchInfo.Capture(currentFailure).Throw();
        return result;
    }

    private sealed record TaskMutationExecution(IProfileMutationWriter Writer, ProfilePhysicalResourceLoan Physical);
    private static void RecordTaskMutationBodyFailure(Exception error)
    { if (TaskMutationCurrent.Value is { } current) current.Writer.RecordBodyFailure(error); else RecordRestoreTaskBody(error); }
    private static void RecordTaskMutationRetirementFailure(Exception error)
    { if (TaskMutationCurrent.Value is { } current) current.Writer.RecordRetirementFailure(error); else RecordRestoreTaskRetirement(error); }
    private static void RegisterTaskPhysical(IAsyncDisposable actual) => TaskActualPhysical?.Retain(actual);
    private static ValueTask RetireTaskMutationPhysicalAsync(IAsyncDisposable actual) =>
        TaskActualPhysical is { } physical ? new(physical.RetireAsync(actual)) : actual.DisposeAsync();
    private static TaskPhysicalRetirement<T> RetainTaskPhysical<T>(T actual) where T : IAsyncDisposable =>
        new(actual, TaskActualPhysical);

    // The actual loan retains an adapter before any disposable factory starts.
    // Raw resources are aliases of that same cached physical retirement owner;
    // existing task scopes still preserve each invocation's first body failure.
    private static T CreateTaskPhysical<T>(Func<T> actualFactory) where T : class, IDisposable =>
        CreateTaskPhysical(actualFactory, TaskActualPhysical);
    private static T CreateTaskPhysical<T>(Func<T> actualFactory, ProfilePhysicalResourceLoan? loan)
        where T : class, IDisposable => loan is null ? actualFactory() :
            ProfilePhysicalResourceScope<T>.Create(actualFactory, loan).Value;
    private static Task<T> CreateTaskPhysicalAsync<T>(Func<Task<T>> actualFactory) where T : class, IDisposable =>
        CreateTaskPhysicalAsync(actualFactory, TaskActualPhysical);
    private static Task<T> CreateTaskPhysicalAsync<T>(Func<Task<T>> actualFactory, ProfilePhysicalResourceLoan? loan)
        where T : class, IDisposable => loan is null ? actualFactory() : CreateOwnedTaskPhysicalAsync(actualFactory, loan);
    private static async Task<T> CreateOwnedTaskPhysicalAsync<T>(Func<Task<T>> actualFactory,
        ProfilePhysicalResourceLoan loan) where T : class, IDisposable =>
        (await ProfilePhysicalResourceScope<T>.CreateAsync(actualFactory, loan).ConfigureAwait(false)).Value;

    private sealed class TaskPhysicalRetirement<T>(T actual, ProfilePhysicalResourceLoan? loan) : IAsyncDisposable where T : IAsyncDisposable
    {
        private readonly T physical = Retain(actual, loan);
        private Exception? scopeBodyFailure;
        private static T Retain(T value, ProfilePhysicalResourceLoan? owner) { owner?.Retain(value); return value; }
        internal void RecordBodyFailure(Exception error) => scopeBodyFailure ??= error;
        public async ValueTask DisposeAsync()
        {
            if (loan is null) { await physical.DisposeAsync().ConfigureAwait(false); return; }
            try { await loan.RetireAsync(physical).ConfigureAwait(false); }
            catch (Exception) when (scopeBodyFailure is not null)
            {
                // This exact scope's body A stays outward. The loan has already
                // retained physical B and its actual failed retirement promise.
            }
        }
    }

    // Each ordinary database scope has its own exact SQLite/helper loan.
    // The Data lifecycle slot depends on this loan before lower I/O begins;
    // a failed higher close cannot release the database exclusion underneath it.
    private sealed class TaskDatabaseLease(ProfilePhysicalResourceLoan? innerPhysical) : IAsyncDisposable
    {
        private ProfileOwnedDatabaseLease? actual;
        internal void AdoptActual(ProfileOwnedDatabaseLease acquired) => actual = acquired;
        internal IProfileMutationExecution EnterExecution()
        {
            var lease = actual ?? throw new TaskSqlOwnershipException();
            if (innerPhysical is null) return RestoreTaskCurrent.Value is not null ?
                EnterRestoreTaskDatabaseExecution(lease) : lease.EnterExecution();
            var previous = TaskMutationCurrent.Value ?? throw new TaskSqlOwnershipException();
            var scoped = new TaskMutationExecution(previous.Writer, innerPhysical);
            var execution = lease.EnterExecution();
            try
            {
                var owned = new TaskDatabaseExecution(execution, previous);
                TaskMutationCurrent.Value = scoped;
                return owned;
            }
            catch (Exception error)
            {
                previous.Writer.RecordBodyFailure(error);
                try { execution.Dispose(); }
                catch (Exception retirement) { previous.Writer.RecordRetirementFailure(retirement); }
                throw;
            }
        }
        internal void RecordBodyFailure(Exception error) => actual?.RecordBodyFailure(error);
        internal void RecordRetirementFailure(Exception error) => actual?.RecordRetirementFailure(error);
        public ValueTask DisposeAsync() => actual is { } lease ? lease.DisposeAsync() :
            innerPhysical is { } pending ? pending.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class TaskDatabaseExecution(IProfileMutationExecution actual,
        TaskMutationExecution previous) : IProfileMutationExecution
    {
        private int live = 1;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref live, 0) == 0) return;
            try { actual.Dispose(); }
            catch (Exception error) { previous.Writer.RecordRetirementFailure(error); throw; }
            finally { TaskMutationCurrent.Value = previous; }
        }
    }

    // Pre-retained before native hash creation. Its cached actual Dispose task
    // keeps the exact helper alive if retirement is uncertain; no data fact or
    // nominal flag acknowledges that the helper or lower database can retire.
    private sealed class TaskSqlHashOwner : IAsyncDisposable
    {
        private readonly object gate = new();
        private IncrementalHash? actual;
        private Task? close;
        internal IncrementalHash Actual => actual ?? throw new TaskSqlOwnershipException();
        internal void Create()
        {
            lock (gate)
                if (actual is not null || close is not null) throw new TaskSqlOwnershipException();
            actual = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (close is not null) return new(close);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
            }
            try
            {
                actual?.Dispose();
                actual = null; // only an actual successful close clears the helper
                admitted.TrySetResult();
            }
            catch (Exception error) { admitted.TrySetException(error); }
            return new(admitted.Task);
        }
    }

    // Composition binds the actual private issued participant before any task
    // call. An interface implementation or parsed owner identifier is not enough.
    public void BindProfileMutationParticipant(IProfileMutationParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
        lock (taskProfileGate)
        {
            if (ReferenceEquals(taskProfileParticipant, participant)) return;
            if (taskProfileParticipant is not null || taskProfileWorkStarted)
                throw new InvalidOperationException("Task profile ownership cannot be replaced after use.");
            taskProfileParticipant = participant;
        }
    }

    private IProfileMutationParticipant? ObserveTaskProfileParticipant()
    {
        lock (taskProfileGate) { taskProfileWorkStarted = true; return taskProfileParticipant; }
    }

    /// <summary>Issues a read only from this store's already configured actual participant.</summary>
    public ProfileMutationReadLease RetainProfileCaptureRead(ProfileMutationDomain actualDomain,
        IProfileMutationPause actualPause)
    {
        ArgumentNullException.ThrowIfNull(actualDomain);
        ArgumentNullException.ThrowIfNull(actualPause);
        IProfileMutationParticipant participant;
        lock (taskProfileGate) participant = taskProfileParticipant ?? throw new TaskSqlOwnershipException();
        actualDomain.RequireOwnParticipant(participant, this);
        return actualDomain.RetainCaptureRead(actualPause, participant, this);
    }

    public Task<ProfileTaskSqlSnapshot> ReadProfileTaskSnapshotAsync(ProfileMutationReadLease actualRead,
        Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumeBorrowedPage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(consumeBorrowedPage);
        IProfileMutationParticipant participant;
        lock (taskProfileGate) participant = taskProfileParticipant ?? throw new TaskSqlOwnershipException();
        ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
        actualRead.RequireCurrentOwnership(participant, this);
        // RunRetained registers its real execution before invoking this producer.
        // The encompassing read stays alive until every page borrower and all
        // physical owners below have retired. It is never closed by its own child.
        var retained = new TaskSqlRead(this, actualRead, participant, consumeBorrowedPage);
        actualRead.RetainPhysicalOwner(retained.Physical); // before the first descriptor/helper start
        return actualRead.RunRetainedAsync(participant, this,
            () => ReadProfileTaskSnapshotCoreAsync(retained, cancellationToken), cancellationToken);
    }

    private sealed class TaskSqlRead(SqliteLocalTaskStore store, ProfileMutationReadLease read,
        IProfileMutationParticipant participant, Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumer)
    {
        internal readonly SqliteLocalTaskStore Store = store;
        internal readonly ProfileMutationReadLease Read = read;
        internal readonly IProfileMutationParticipant Participant = participant;
        internal readonly Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> ConsumeBorrowedPage = consumer;
        internal readonly ProfilePhysicalResourceLoan Physical = new(read.RecordRetirementFailure);
        internal ProfileOwnedDatabaseLease? Lifecycle;
        internal SqliteConnection? Connection;
        internal SqliteTransaction? Transaction;
        internal ProfileLogicalSqlTextEncoding? TextEncoding;
        internal long? UserVersion;
        internal long MetadataBytes = 64;
        internal readonly List<ProfileTaskSqlSchemaObject> Schema = new();
        internal readonly List<ProfileTaskSqlTable> Tables = new();
        internal readonly List<ProfileLogicalSqlTableObservation> Observations = new();
        internal readonly HashSet<string> RowEofKnown = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> RowIdNames = new(StringComparer.Ordinal);
        internal readonly List<Exception> RetirementFailures = new();
        private readonly HashSet<Exception> retirementErrors = new(ReferenceEqualityComparer.Instance);
        internal ProfileTaskSqlSnapshot Known = new(ProfileLogicalSqlReadState.Unobserved, null, null, null,
            Array.Empty<ProfileTaskSqlSchemaObject>(), Array.Empty<ProfileTaskSqlTable>(), false, null, Array.Empty<Exception>());
        internal Exception? FirstFailure;
        internal ProfileLogicalSqlFault? FirstFault;
        internal bool ReadCommitKnown;
        internal ProfileTaskSqlStoragePresence Presence;
        internal bool Live = true;
        internal void Record(Exception error, ProfileLogicalSqlFault fault)
        { if (FirstFailure is null) { FirstFailure = error; FirstFault = fault; } Read.RecordBodyFailure(error); }
        internal void RecordRetirement(Exception error)
        {
            if (!retirementErrors.Add(error)) return;
            if (FirstFailure is null) { FirstFailure = error; FirstFault = ProfileLogicalSqlFault.Read; }
            RetirementFailures.Add(error);
            // Physical owns the one actual retirement report to the read lease.
        }
    }

    private void RequireTaskSqlRead(TaskSqlRead value, bool requireSql = true)
    {
        if (!ReferenceEquals(value.Store, this) || !value.Live || !ReferenceEquals(value.Participant, taskProfileParticipant)) throw new TaskSqlOwnershipException();
        value.Read.RequireCurrentOwnership(value.Participant, this);
        if (!requireSql) return;
        if (value.Lifecycle is null || value.Lifecycle.SafeFileHandle.IsClosed || value.Connection?.State != ConnectionState.Open ||
            value.Transaction is null || !ReferenceEquals(value.Transaction.Connection, value.Connection)) throw new TaskSqlOwnershipException();
        var config = new SqliteConnectionStringBuilder(value.Connection.ConnectionString);
        if (config.Mode != SqliteOpenMode.ReadOnly || config.Pooling ||
            !string.Equals(Path.GetFullPath(config.DataSource), Path.GetFullPath(databasePath), StringComparison.Ordinal)) throw new TaskSqlOwnershipException();
    }

    private async Task<ProfileTaskSqlSnapshot> ReadProfileTaskSnapshotCoreAsync(TaskSqlRead retained, CancellationToken token)
    {
        var phase = ProfileLogicalSqlFault.Ownership;
        try
        {
            RequireTaskSqlRead(retained, false); token.ThrowIfCancellationRequested();
            retained.Presence = ObserveTaskSnapshotStoragePresence(token);
            if (retained.Presence == ProfileTaskSqlStoragePresence.Absent)
            {
                retained.Known = retained.Known with { StoragePresence = retained.Presence };
                return retained.Known;
            }
            // Existing-only lifecycle and key lookup. This path never initializes,
            // imports legacy JSON, generates an ID/key or creates a database/lock.
            retained.Lifecycle = await retained.Read.AcquireExistingOwnedDatabaseLifecycleAsync(databasePath, token,
                retained.Physical).ConfigureAwait(false);
            // The lifecycle slot owns the exact inner-loan dependency. Retaining
            // its composite separately avoids putting it inside its own guard.
            retained.Read.RetainPhysicalOwner(retained.Lifecycle);
            phase = ProfileLogicalSqlFault.Read;
            // Re-observe all fixed sidecars after the actual existing lifecycle
            // exclusion is held. Recovery journals and unavailable or linked
            // paths cannot be silently treated as a clean existing source.
            if (ObserveTaskSnapshotStoragePresence(token) != ProfileTaskSqlStoragePresence.Existing)
                throw new TaskSqlOwnershipException();
            if (encryptAtRest)
            {
                HoldObservedRollbackJournal(token);
                if (await ReadTaskSnapshotPlaintextHeaderAsync(retained, token).ConfigureAwait(false))
                    throw new PlaintextLocalTaskDatabaseHeldException();
                await ValidateTaskSnapshotWalHeaderAsync(retained, token).ConfigureAwait(false);
            }
            retained.Connection = await OpenTaskSnapshotConnectionAsync(retained, token).ConfigureAwait(false);
            retained.Transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await retained.Connection.BeginTransactionAsync(token).ConfigureAwait(false), retained.Physical).ConfigureAwait(false);
            retained.Physical.Retain(retained.Transaction);
            RequireTaskSqlRead(retained);
            phase = ProfileLogicalSqlFault.Schema;
            await ReadTaskSqlEncodingAsync(retained, token).ConfigureAwait(false);
            await ReadTaskSqlSchemaAsync(retained, token).ConfigureAwait(false);
            long totalRows = 0, totalEncoded = 0;
            foreach (var table in retained.Tables)
            {
                phase = ProfileLogicalSqlFault.Read;
                var observed = await PreflightTaskSqlTableAsync(retained, table.PageSchema, actual => retained.Observations.Add(actual), token).ConfigureAwait(false);
                totalRows = checked(totalRows + observed.ObservedRowCount);
                totalEncoded = checked(totalEncoded + observed.ObservedRawBytes + observed.ObservedRowCount *
                    (table.PageSchema.Columns.Count * 9L + (table.PageSchema.HasSourceRowId ? 8 : 0) +
                    ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table.PageSchema) + 4L));
                RetainTaskSqlKnown(retained, ProfileLogicalSqlReadState.Incomplete, ProfileLogicalSqlFault.Read);
                if (totalRows > ProfileTaskSqlSnapshotCodec.MaximumRows || totalEncoded > ProfileTaskSqlSnapshotCodec.MaximumAggregateBytes)
                    throw new TaskSqlCapacityException();
            }
            // No page allocation or consumer call occurs before every physical
            // table has passed same-transaction count/type/length preflight.
            var preflightMetadata = ProfileTaskSqlSnapshotCodec.Encode(
                BuildTaskSqlKnown(retained, ProfileLogicalSqlReadState.Incomplete, ProfileLogicalSqlFault.Read, false));
            CryptographicOperations.ZeroMemory(preflightMetadata);
            for (var i = 0; i < retained.Observations.Count; i++)
            {
                var index = i;
                await ReadTaskSqlTableAsync(retained, retained.Observations[i], actual =>
                { retained.Observations[index] = actual; RetainTaskSqlKnown(retained, ProfileLogicalSqlReadState.Incomplete, ProfileLogicalSqlFault.Read); }, token).ConfigureAwait(false);
            }
            RequireTaskSqlRead(retained); token.ThrowIfCancellationRequested();
            var candidate = BuildTaskSqlKnown(retained, ProfileLogicalSqlReadState.Complete, null, true);
            var validation = ProfileTaskSqlSnapshotCodec.Encode(candidate);
            CryptographicOperations.ZeroMemory(validation);
            await retained.Transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            retained.Known = candidate; retained.ReadCommitKnown = true; // Immediate actual read-commit knowledge.
        }
        catch (Exception error)
        {
            retained.Record(error, TaskSqlClassify(error, phase));
            if (retained.Presence == ProfileTaskSqlStoragePresence.Unobserved)
                retained.Presence = ProfileTaskSqlStoragePresence.Unavailable;
            if (!retained.ReadCommitKnown)
                try { RetainTaskSqlKnown(retained, retained.Schema.Count == 0 ? ProfileLogicalSqlReadState.Unavailable : ProfileLogicalSqlReadState.Incomplete,
                    retained.FirstFault ?? phase); } catch (Exception) { /* Keep prior actual facts and first failure. */ }
        }
        finally
        {
            // Attempt every exact inner resource in reverse acquisition order.
            // The lower slot independently joins this same cached physical loan;
            // uncertainty retains the actual database exclusion, even when the
            // encompassing read later attempts its independently owned slot.
            try { await retained.Physical.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); }
            if (retained.Lifecycle is not null)
                try { await retained.Lifecycle.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { retained.RecordRetirement(error); }
            retained.Live = false;
        }
        return retained.Known with { FirstFailure = retained.FirstFailure, RetirementFailures = retained.RetirementFailures.AsReadOnly() };
    }

    private static ProfileTaskSqlSnapshot BuildTaskSqlKnown(TaskSqlRead retained, ProfileLogicalSqlReadState state,
        ProfileLogicalSqlFault? fault, bool committed)
    {
        var tables = retained.Tables.Select((t, i) => t with
        {
            Observation = i < retained.Observations.Count ? retained.Observations[i] : t.Observation,
            ObservationState = i >= retained.Observations.Count ? ProfileTaskSqlTableObservationState.SchemaOnly :
                retained.RowEofKnown.Contains(t.PageSchema.Name) ? ProfileTaskSqlTableObservationState.RowsRead : ProfileTaskSqlTableObservationState.Counted
        }).ToArray();
        return new(state, fault, retained.TextEncoding, retained.UserVersion, Array.AsReadOnly(retained.Schema.ToArray()),
            Array.AsReadOnly(tables), committed, retained.FirstFailure, Array.AsReadOnly(retained.RetirementFailures.ToArray()))
            { StoragePresence = retained.Presence };
    }
    private static void RetainTaskSqlKnown(TaskSqlRead retained, ProfileLogicalSqlReadState state, ProfileLogicalSqlFault fault) =>
        retained.Known = BuildTaskSqlKnown(retained, state, fault, false);

    private static bool ObserveTaskSnapshotRegularFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) ||
                new FileInfo(path).LinkTarget is not null) throw new TaskSqlOwnershipException();
            return true;
        }
        catch (FileNotFoundException) { return false; }
        // An unavailable parent, permissions or I/O error never means absent.
    }

    private ProfileTaskSqlStoragePresence ObserveTaskSnapshotStoragePresence(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var databaseExists = ObserveTaskSnapshotRegularFile(databasePath);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            token.ThrowIfCancellationRequested();
            var exists = ObserveTaskSnapshotRegularFile(databasePath + suffix);
            if (exists && (!databaseExists || suffix == "-journal")) throw new TaskSqlOwnershipException();
        }
        return databaseExists ? ProfileTaskSqlStoragePresence.Existing : ProfileTaskSqlStoragePresence.Absent;
    }

    private sealed record TaskExistingReadContext(ProfilePhysicalResourceLoan Physical, Action Require,
        Action<Exception> RecordBody, Action<Exception> RecordRetirement);
    private TaskExistingReadContext ExistingTaskSnapshotContext(TaskSqlRead retained,
        Func<Exception, ProfileLogicalSqlFault>? classify = null) =>
        new(retained.Physical, () => RequireTaskSqlRead(retained, false),
            error => retained.Record(error, classify?.Invoke(error) ?? ProfileLogicalSqlFault.Read), retained.RecordRetirement);
    private Task<SqliteConnection> OpenTaskSnapshotConnectionAsync(TaskSqlRead retained, CancellationToken token) =>
        OpenExistingTaskReadConnectionAsync(ExistingTaskSnapshotContext(retained), token);
    private async Task<SqliteConnection> OpenExistingTaskReadConnectionAsync(TaskExistingReadContext retained, CancellationToken token)
    {
        SqliteConnection? actual = null; SqliteCommand? command = null; Exception? first = null;
        try
        {
            retained.Require(); SqliteRuntime.Initialize();
            string? key = null;
            if (encryptAtRest)
            {
                key = await ProfileSecretRead.ReadAsync(platformServices.SecretStore, EncryptionKeyName,
                    retained.Physical, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(key)) throw new FileNotFoundException("The established task database key is unavailable.");
            }
            actual = CreateTaskPhysical(() => new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false }.ToString()), retained.Physical);
            retained.Physical.Retain(actual);
            await actual.OpenAsync(token).ConfigureAwait(false);
            if (encryptAtRest)
            {
                command = CreateTaskPhysical(() => actual.CreateCommand(), retained.Physical); retained.Physical.Retain(command);
                command.CommandText = $"PRAGMA key = '{key!.Replace("'", "''", StringComparison.Ordinal)}';";
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                try { await retained.Physical.RetireAsync(command).ConfigureAwait(false); command = null; }
                catch (Exception error) { retained.RecordRetirement(error); throw; }
                command = CreateTaskPhysical(() => actual.CreateCommand(), retained.Physical); retained.Physical.Retain(command); command.CommandText = "PRAGMA cipher_version;";
                if (string.IsNullOrWhiteSpace(Convert.ToString(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture)))
                    throw new InvalidDataException("The established encrypted task database cannot be read.");
            }
            if (command is not null)
                try { await retained.Physical.RetireAsync(command).ConfigureAwait(false); command = null; }
                catch (Exception error) { retained.RecordRetirement(error); first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return actual;
        }
        catch (Exception error) { first ??= error; retained.RecordBody(error); }
        if (command is not null) try { await retained.Physical.RetireAsync(command).ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); first ??= error; }
        if (actual is not null) try { await retained.Physical.RetireAsync(actual).ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); first ??= error; }
        ExceptionDispatchInfo.Capture(first!).Throw(); throw first!;
    }

    private static SqliteCommand CreateTaskSqlCommand(TaskSqlRead retained, string sql)
    {
        var command = CreateTaskPhysical(() => retained.Connection!.CreateCommand(), retained.Physical); retained.Physical.Retain(command);
        command.Transaction = retained.Transaction; command.CommandText = sql; return command;
    }

    private Task<bool> ReadTaskSnapshotPlaintextHeaderAsync(TaskSqlRead retained, CancellationToken token) =>
        ReadExistingTaskPlaintextHeaderAsync(ExistingTaskSnapshotContext(retained), token);
    private async Task<bool> ReadExistingTaskPlaintextHeaderAsync(TaskExistingReadContext retained, CancellationToken token)
    {
        FileStream? actual = null; Exception? first = null; bool plaintext = false;
        var header = new byte[PlaintextSqliteHeader.Length];
        try
        {
            retained.Require(); token.ThrowIfCancellationRequested();
            actual = CreateTaskPhysical(() => new FileStream(databasePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, PlaintextSqliteHeader.Length,
                FileOptions.Asynchronous | FileOptions.SequentialScan), retained.Physical);
            retained.Physical.Retain(actual);
            var count = await actual.ReadAtLeastAsync(header, header.Length, false, token).ConfigureAwait(false);
            plaintext = count == header.Length && header.AsSpan().SequenceEqual(PlaintextSqliteHeader);
        }
        catch (Exception error) { first = error; retained.RecordBody(error); }
        finally
        {
            try { if (actual is not null) await retained.Physical.RetireAsync(actual).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; retained.RecordRetirement(error); }
            CryptographicOperations.ZeroMemory(header);
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return plaintext;
    }

    private Task ValidateTaskSnapshotWalHeaderAsync(TaskSqlRead retained, CancellationToken token) =>
        ValidateExistingTaskWalHeaderAsync(ExistingTaskSnapshotContext(retained, error => TaskSqlClassify(error, ProfileLogicalSqlFault.Read)), token);
    private async Task ValidateExistingTaskWalHeaderAsync(TaskExistingReadContext retained, CancellationToken token)
    {
        const int length = 32; var wal = databasePath + "-wal";
        retained.Require(); token.ThrowIfCancellationRequested();
        if (!ObserveTaskSnapshotRegularFile(wal)) return;
        FileStream? actual = null; Exception? first = null; var header = new byte[length];
        try
        {
            actual = CreateTaskPhysical(() => new FileStream(wal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                length, FileOptions.Asynchronous | FileOptions.SequentialScan), retained.Physical);
            retained.Physical.Retain(actual);
            // The length comes from the actual retained descriptor. Empty WAL
            // still reaches helper retirement and reports any retirement failure.
            if (actual.Length != 0)
            {
                if (await actual.ReadAtLeastAsync(header, length, false, token).ConfigureAwait(false) != length)
                    throw new TaskSqlMalformedException();
                var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
                var encoded = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
                var pageSize = encoded == 1 ? 65536u : encoded;
                if (magic is not (0x377F0682 or 0x377F0683) || pageSize is < 512 or > 65536 || (pageSize & (pageSize - 1)) != 0)
                    throw new TaskSqlMalformedException();
            }
        }
        catch (Exception error) { first = error; retained.RecordBody(error); }
        finally
        {
            try { if (actual is not null) await retained.Physical.RetireAsync(actual).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; retained.RecordRetirement(error); }
            CryptographicOperations.ZeroMemory(header);
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task ReadTaskSqlEncodingAsync(TaskSqlRead retained, CancellationToken token)
    {
        SqliteCommand? command = null; SqliteDataReader? rows = null; Exception? first = null;
        try
        {
            command = CreateTaskSqlCommand(retained, "PRAGMA encoding;"); rows = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), retained.Physical).ConfigureAwait(false); retained.Physical.Retain(rows);
            if (!await rows.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlSchemaException();
            retained.TextEncoding = rows.GetString(0) switch { "UTF-8" => ProfileLogicalSqlTextEncoding.Utf8,
                "UTF-16le" => ProfileLogicalSqlTextEncoding.Utf16LittleEndian, "UTF-16be" => ProfileLogicalSqlTextEncoding.Utf16BigEndian, _ => throw new TaskSqlSchemaException() };
            if (await rows.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlSchemaException();
        }
        catch (Exception error) { first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally { await RetireTaskSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        command = null; rows = null; first = null;
        try
        {
            command = CreateTaskSqlCommand(retained, "PRAGMA user_version;"); rows = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), retained.Physical).ConfigureAwait(false); retained.Physical.Retain(rows);
            if (!await rows.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlSchemaException();
            retained.UserVersion = rows.GetInt64(0);
            if (retained.UserVersion < int.MinValue || retained.UserVersion > int.MaxValue || await rows.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlSchemaException();
        }
        catch (Exception error) { first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally { await RetireTaskSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task ReadTaskSqlSchemaAsync(TaskSqlRead retained, CancellationToken token)
    {
        SqliteCommand? command = null; SqliteDataReader? rows = null; Exception? first = null;
        var physical = new List<(string Name, string Kind, bool WithoutRowId)>();
        try
        {
            command = CreateTaskSqlCommand(retained, """
                SELECT CAST(s.name AS BLOB),s.type,CAST(s.tbl_name AS BLOB),s.rootpage,CAST(s.sql AS BLOB),
                    typeof(s.name),typeof(s.tbl_name),typeof(s.sql),length(CAST(s.sql AS BLOB)),p.type,p.wr,
                    length(CAST(s.name AS BLOB)),length(CAST(s.tbl_name AS BLOB))
                FROM main.sqlite_schema AS s LEFT JOIN pragma_table_list AS p
                    ON p.schema='main' AND p.name=s.name COLLATE BINARY
                ORDER BY CAST(s.name AS BLOB) LIMIT 257;
                """);
            rows = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), retained.Physical).ConfigureAwait(false); retained.Physical.Retain(rows);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                if (retained.Schema.Count == ProfileTaskSqlSnapshotCodec.MaximumSchemaObjects) throw new TaskSqlCapacityException();
                if (rows.GetString(5) != "text" || rows.GetString(6) != "text" || rows.GetString(7) is not ("text" or "null")) throw new TaskSqlMalformedException();
                var name = ReadTaskSqlBoundedText(retained, rows, 0, 11, 256, retained.TextEncoding!.Value);
                var kind = rows.GetString(1); var table = ReadTaskSqlBoundedText(retained, rows, 2, 12, 256, retained.TextEncoding.Value);
                _ = TaskSqlIdentifier(name); _ = TaskSqlIdentifier(table);
                var sql = rows.IsDBNull(4) ? null : ReadTaskSqlBoundedText(retained, rows, 4, 8, ProfileTaskSqlSnapshotCodec.MaximumMetadataBytes, retained.TextEncoding.Value);
                retained.MetadataBytes = checked(retained.MetadataBytes + 512L + (sql is null ? 0 : Encoding.UTF8.GetByteCount(sql)));
                if (retained.MetadataBytes > ProfileTaskSqlSnapshotCodec.MaximumMetadataBytes / 2) throw new TaskSqlCapacityException();
                retained.Schema.Add(new(name, kind, table, rows.GetInt64(3), sql));
                if (kind == "table")
                {
                    if (rows.IsDBNull(9) || rows.IsDBNull(10)) throw new TaskSqlSchemaException();
                    physical.Add((name, rows.GetString(9), rows.GetInt64(10) != 0));
                }
            }
        }
        catch (Exception error) { first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally { await RetireTaskSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        // Raw schema names are ASCII identifiers, so source encoding order and
        // ordinal canonical order coincide. Unknown physical tables are observed
        // wholly rather than silently omitted; they still confer no restore rights.
        if (!physical.Any(t => t.Name == "local_tasks") || !physical.Any(t => t.Name == "local_task_metadata")) throw new TaskSqlSchemaException();
        if (physical.Count > ProfileTaskSqlSnapshotCodec.MaximumTables) throw new TaskSqlCapacityException();
        foreach (var table in physical.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            await ReadTaskSqlColumnsAsync(retained, table.Name, columns =>
            {
                var visible = ProfileTaskSqlSnapshotCodec.PageColumns(columns);
                var root = retained.Schema.Single(s => s.Name == table.Name);
                var raw = Encoding.UTF8.GetBytes(root.Sql ?? throw new TaskSqlSchemaException()); string sha;
                try { sha = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant(); }
                finally { CryptographicOperations.ZeroMemory(raw); }
                var page = ProfileLogicalSnapshotCodec.CaptureTable(retained.Tables.Count, table.Name, !table.WithoutRowId,
                    ProfileLogicalSqlTableClass.Persisted, sha, visible);
                if (!table.WithoutRowId)
                {
                    var actualRowId = new[] { "_rowid_", "rowid", "oid" }.FirstOrDefault(n =>
                        !columns.Any(c => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)));
                    if (actualRowId is null) throw new TaskSqlSchemaException(); retained.RowIdNames.Add(table.Name, actualRowId);
                }
                retained.Tables.Add(new(page, table.Kind, columns, new(page, 0, 0, 0, 0, 0, null, 0, 0)));
                retained.MetadataBytes = checked(retained.MetadataBytes + 512L);
                if (retained.MetadataBytes > ProfileTaskSqlSnapshotCodec.MaximumMetadataBytes) throw new TaskSqlCapacityException();
                RetainTaskSqlKnown(retained, ProfileLogicalSqlReadState.Incomplete, ProfileLogicalSqlFault.Schema);
            }, token).ConfigureAwait(false);
        }
    }

    private async Task ReadTaskSqlColumnsAsync(TaskSqlRead retained, string table,
        Action<IReadOnlyList<ProfileTaskSqlColumn>> retainObserved, CancellationToken token)
    {
        SqliteCommand? command = null; SqliteDataReader? rows = null; Exception? first = null;
        var columns = new List<ProfileTaskSqlColumn>();
        try
        {
            command = CreateTaskSqlCommand(retained, "SELECT cid,CAST(name AS BLOB),CAST(type AS BLOB),[notnull],CAST(dflt_value AS BLOB),pk,hidden," +
                "typeof(name),length(CAST(name AS BLOB)),typeof(type),length(CAST(type AS BLOB)),typeof(dflt_value),length(CAST(dflt_value AS BLOB))" +
                " FROM pragma_table_xinfo($table,'main') ORDER BY cid LIMIT 129;");
            command.Parameters.AddWithValue("$table", table); rows = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), retained.Physical).ConfigureAwait(false); retained.Physical.Retain(rows);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                if (columns.Count == ProfileTaskSqlSnapshotCodec.MaximumColumns) throw new TaskSqlCapacityException();
                if (rows.GetInt64(0) != columns.Count || rows.GetInt64(3) is < 0 or > 1 || rows.GetInt64(6) is < 0 or > 3) throw new TaskSqlSchemaException();
                if (rows.GetString(7) != "text" || rows.GetString(9) != "text" || rows.GetString(11) is not ("text" or "null")) throw new TaskSqlMalformedException();
                var name = ReadTaskSqlBoundedText(retained, rows, 1, 8, 256, retained.TextEncoding!.Value); _ = TaskSqlIdentifier(name);
                var type = ReadTaskSqlBoundedText(retained, rows, 2, 10, 256, retained.TextEncoding.Value);
                var defaultSql = rows.IsDBNull(4) ? null : ReadTaskSqlBoundedText(retained, rows, 4, 12, 4096, retained.TextEncoding.Value);
                retained.MetadataBytes = checked(retained.MetadataBytes + 64L + Encoding.UTF8.GetByteCount(name) +
                    Encoding.UTF8.GetByteCount(type) + (defaultSql is null ? 0 : Encoding.UTF8.GetByteCount(defaultSql)));
                if (retained.MetadataBytes > ProfileTaskSqlSnapshotCodec.MaximumMetadataBytes) throw new TaskSqlCapacityException();
                columns.Add(new(name, type, checked((int)rows.GetInt64(5)), rows.GetInt64(3) == 1, checked((int)rows.GetInt64(6)), defaultSql));
            }
            if (columns.Count == 0) throw new TaskSqlSchemaException();
            retainObserved(columns.AsReadOnly()); // Actual EOF/columns before helper cleanup.
        }
        catch (Exception error) { first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally { await RetireTaskSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static async Task RetireTaskSqlPhysicalAsync(TaskSqlRead retained, IAsyncDisposable? actual)
    {
        if (actual is null) return;
        try { await retained.Physical.RetireAsync(actual).ConfigureAwait(false); }
        catch (Exception error) { retained.RecordRetirement(error); }
    }
    private async Task<ProfileLogicalSqlTableObservation> PreflightTaskSqlTableAsync(TaskSqlRead retained,
        ProfileLogicalSqlTable table, Action<ProfileLogicalSqlTableObservation> retainObserved, CancellationToken token)
    {
        SqliteCommand? command = null; SqliteDataReader? rows = null; Exception? first = null;
        ProfileLogicalSqlTableObservation? known = null;
        var name = TaskSqlIdentifier(table.Name);
        var lengths = table.Columns.Select(c => "CASE typeof(" + TaskSqlIdentifier(c.Name) + ") WHEN 'text' THEN length(CAST(" + TaskSqlIdentifier(c.Name) +
            " AS BLOB)) WHEN 'blob' THEN length(" + TaskSqlIdentifier(c.Name) + ") ELSE 0 END").ToArray();
        var scalars = table.Columns.Select(c => "typeof(" + TaskSqlIdentifier(c.Name) + ") IN ('null','integer','real','text','blob')").ToArray();
        var direct = table.Columns.Where(c => c.ReferenceKind.HasFlag(ProfileLogicalSqlReferenceKind.DirectBlobKey))
            .Select(c => "CASE WHEN " + TaskSqlIdentifier(c.Name) + " IS NULL THEN 0 ELSE 1 END").ToArray();
        var carrier = table.Columns.Where(c => c.ReferenceKind.HasFlag(ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier))
            .Select(c => "CASE WHEN " + TaskSqlIdentifier(c.Name) + " IS NULL THEN 0 ELSE 1 END").ToArray();
        var raw = string.Join("+", lengths); var maximum = "max(" + string.Join(",", lengths.Prepend("0")) + ")";
        string Sum(string[] values) => values.Length == 0 ? "0" : string.Join("+", values);
        try
        {
            command = CreateTaskSqlCommand(retained, table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly
                ? "SELECT COUNT(*),0,0,0,1,0,0 FROM " + name + ";"
                : "SELECT COUNT(*),COALESCE(SUM(raw_bytes),0),COALESCE(MAX(raw_bytes),0),COALESCE(MAX(scalar_max),0),COALESCE(MIN(valid),1)," +
                    "COALESCE(SUM(direct_count),0),COALESCE(SUM(carrier_count),0) FROM (SELECT " + raw + " AS raw_bytes," + maximum + " AS scalar_max," +
                    "CASE WHEN " + string.Join(" AND ", scalars) + " THEN 1 ELSE 0 END AS valid," + Sum(direct) + " AS direct_count," + Sum(carrier) + " AS carrier_count FROM " + name + ");");
            rows = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), retained.Physical).ConfigureAwait(false); retained.Physical.Retain(rows);
            if (!await rows.ReadAsync(token).ConfigureAwait(false)) throw new TaskSqlMalformedException();
            var count = rows.GetInt64(0); var bytes = rows.GetInt64(1); var rowMax = rows.GetInt64(2); var scalarMax = rows.GetInt64(3);
            var valid = rows.GetInt64(4); var directCount = rows.GetInt64(5); var carrierCount = rows.GetInt64(6);
            if (count < 0 || bytes < 0 || rowMax < 0 || scalarMax < 0 || directCount < 0 || carrierCount < 0 || valid != 1) throw new TaskSqlMalformedException();
            known = new(table, count, bytes, 0, 0, 0, null, directCount, carrierCount);
            retainObserved(known); // Actual count/byte/reference tuple before capacity checks/retirement.
            if (table.Classification == ProfileLogicalSqlTableClass.Persisted && (count > ProfileTaskSqlSnapshotCodec.MaximumRows ||
                scalarMax > ProfileTaskSqlSnapshotCodec.MaximumScalarBytes || bytes > ProfileTaskSqlSnapshotCodec.MaximumAggregateBytes ||
                rowMax + table.Columns.Count * 9L + (table.HasSourceRowId ? 8 : 0) + ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table) > ProfileTaskSqlSnapshotCodec.MaximumPageBytes))
                throw new TaskSqlCapacityException();
        }
        catch (Exception error) { first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Read)); }
        finally { await RetireTaskSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!;
    }

    private async Task ReadTaskSqlTableAsync(TaskSqlRead retained, ProfileLogicalSqlTableObservation preflight,
        Action<ProfileLogicalSqlTableObservation> retainActual, CancellationToken token)
    {
        var table = preflight.Table; SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        var raw = new List<(long? RowId, IReadOnlyList<ProfileLogicalSqlCell> Values)>();
        ProfileLogicalSqlPage? previous = null; long rows = 0, pages = 0, encodedTotal = 0;
        var sequenceOwner = new TaskSqlHashOwner();
        retained.Physical.Retain(sequenceOwner); // before native hash/projection/read work
        IncrementalHash sequence = null!;
        var projection = table.Columns.Select(c => "typeof(" + TaskSqlIdentifier(c.Name) + ")," + TaskSqlIdentifier(c.Name) +
            ",CASE WHEN typeof(" + TaskSqlIdentifier(c.Name) + ") IN ('text','blob') THEN CAST(" + TaskSqlIdentifier(c.Name) + " AS BLOB) ELSE NULL END" +
            ",CASE WHEN typeof(" + TaskSqlIdentifier(c.Name) + ") IN ('text','blob') THEN length(CAST(" + TaskSqlIdentifier(c.Name) + " AS BLOB)) ELSE NULL END");
        var order = table.HasSourceRowId ? TaskSqlIdentifier(retained.RowIdNames[table.Name]) + " ASC" : string.Join(",", table.Columns.Where(c => c.PrimaryKeyOrder > 0).OrderBy(c => c.PrimaryKeyOrder)
            .SelectMany(c => TaskSqlCanonicalOrder(c.Name)));
        try
        {
            sequenceOwner.Create(); sequence = sequenceOwner.Actual;
            RequireTaskSqlRead(retained);
            command = CreateTaskSqlCommand(retained, "SELECT " + (table.HasSourceRowId ? TaskSqlIdentifier(retained.RowIdNames[table.Name]) + "," : "") +
                string.Join(",", projection) + " FROM " + TaskSqlIdentifier(table.Name) + " ORDER BY " + order + ";");
            reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token), retained.Physical).ConfigureAwait(false); retained.Physical.Retain(reader);
            long pageBytes = ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (rows + raw.Count >= preflight.ObservedRowCount) throw new TaskSqlMalformedException();
                var cells = new List<ProfileLogicalSqlCell>(table.Columns.Count); long? rowId = table.HasSourceRowId ? reader.GetInt64(0) : null;
                long rowBytes = table.HasSourceRowId ? 8 : 0;
                try
                {
                    for (var i = 0; i < table.Columns.Count; i++)
                    {
                        var offset = (table.HasSourceRowId ? 1 : 0) + i * 4; var kind = reader.GetString(offset);
                        ProfileLogicalSqlCell cell;
                        if (kind is "text" or "blob")
                        {
                            RequireTaskSqlRead(retained);
                            if (!TryReadTaskSqlRawLength(reader, offset + 2, offset + 3, out var length)) throw new TaskSqlMalformedException();
                            if (length < 0) throw new TaskSqlMalformedException();
                            if (length > ProfileTaskSqlSnapshotCodec.MaximumScalarBytes) throw new TaskSqlCapacityException();
                            var input = ProfilePhysicalResourceScope<TaskSqlRawInput>.Create(static () => new TaskSqlRawInput(), retained.Physical);
                            Exception? inputFailure = null;
                            try
                            {
                                var bytes = input.Value.Bytes = reader.GetFieldValue<byte[]>(offset + 2);
                                if (bytes.LongLength != length) throw new TaskSqlMalformedException();
                                if (kind == "text")
                                    try { ProfileLogicalSnapshotCodec.ValidateRawText(retained.TextEncoding!.Value, bytes); }
                                    catch (DecoderFallbackException error) { retained.Record(error, ProfileLogicalSqlFault.Corrupt); throw; }
                                cell = ProfileLogicalSnapshotCodec.CaptureCell(kind == "text" ? ProfileLogicalSqlCellKind.TextBytes : ProfileLogicalSqlCellKind.Blob, 0, bytes);
                            }
                            catch (Exception error)
                            {
                                inputFailure = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Read));
                                input.RecordBodyFailure(error); throw;
                            }
                            finally
                            {
                                try { input.Dispose(); }
                                catch (Exception error) { retained.RecordRetirement(error); if (inputFailure is null) throw; }
                            }
                        }
                        else cell = kind switch
                        {
                            "null" => ProfileLogicalSnapshotCodec.CaptureCell(ProfileLogicalSqlCellKind.Null),
                            "integer" => ProfileLogicalSnapshotCodec.CaptureCell(ProfileLogicalSqlCellKind.Integer, reader.GetInt64(offset + 1)),
                            "real" => ProfileLogicalSnapshotCodec.CaptureCell(ProfileLogicalSqlCellKind.Real, BitConverter.DoubleToInt64Bits(reader.GetDouble(offset + 1))),
                            _ => throw new TaskSqlMalformedException()
                        };
                        cells.Add(cell); rowBytes = checked(rowBytes + ProfileLogicalSnapshotCodec.EncodedCellBytes(cell));
                    }
                    if (raw.Count > 0 && (raw.Count >= ProfileTaskSqlSnapshotCodec.MaximumRowsPerPage || pageBytes + rowBytes > ProfileTaskSqlSnapshotCodec.MaximumPageBytes))
                    { await Deliver().ConfigureAwait(false); pageBytes = ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table); }
                    raw.Add((rowId, cells)); pageBytes = checked(pageBytes + rowBytes); cells = new();
                }
                finally { foreach (var cell in cells) ProfileLogicalSnapshotCodec.RetireCell(cell); }
            }
            if (raw.Count > 0) await Deliver().ConfigureAwait(false);
            if (rows != preflight.ObservedRowCount) throw new TaskSqlMalformedException();
            var digest = Convert.ToHexString(sequence.GetHashAndReset()).ToLowerInvariant();
            retained.RowEofKnown.Add(table.Name);
            retainActual(preflight with { DeliveredRowCount = rows, DeliveredPageCount = pages, DeliveredEncodedBytes = encodedTotal, DeliveredPageSequenceSha256 = digest });
        }
        catch (Exception error) { first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Read)); }
        finally
        {
            foreach (var row in raw) foreach (var cell in row.Values) ProfileLogicalSnapshotCodec.RetireCell(cell);
            if (previous is not null) ProfileLogicalSnapshotCodec.RetirePageBuffers(previous);
            await RetireTaskSqlHelperAsync(retained, reader, command, error => first ??= error).ConfigureAwait(false);
            try { await retained.Physical.RetireAsync(sequenceOwner).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; retained.RecordRetirement(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();

        async Task Deliver()
        {
            ProfileLogicalSqlPage? page = null; byte[]? frame = null; Exception? deliveryFirst = null;
            try
            {
                page = ProfileLogicalSnapshotCodec.CapturePage(table, retained.TextEncoding!.Value, pages, rows, raw);
                if (previous is not null && ProfileLogicalSnapshotCodec.CompareRows(table, previous.Rows[^1], page.Rows[0]) >= 0) throw new TaskSqlMalformedException();
                frame = ProfileLogicalSnapshotCodec.EncodePage(page); RequireTaskSqlRead(retained);
                try
                {
                    var actualConsumer = retained.ConsumeBorrowedPage(table, frame) ?? throw TaskSqlOwnership();
                    // Already retained encompassing producer awaits the actual
                    // consumer before any page buffer or reader retirement.
                    await actualConsumer.ConfigureAwait(false);
                }
                catch (Exception error) { retained.Record(error, ProfileLogicalSqlFault.Consumer); throw; }
                rows = checked(rows + raw.Count); pages++; encodedTotal = checked(encodedTotal + frame.Length + 4L);
                retainActual(preflight with { DeliveredRowCount = rows, DeliveredPageCount = pages, DeliveredEncodedBytes = encodedTotal });
                var prefixBytes = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefixBytes, frame.Length);
                sequence.AppendData(prefixBytes); sequence.AppendData(frame);
                if (previous is not null) ProfileLogicalSnapshotCodec.RetirePageBuffers(previous);
                previous = ProfileLogicalSnapshotCodec.CapturePage(table, retained.TextEncoding!.Value, 0, 0,
                    new[] { (page.Rows[^1].SourceRowId, page.Rows[^1].Values) });
                retainActual(preflight with { DeliveredRowCount = rows, DeliveredPageCount = pages, DeliveredEncodedBytes = encodedTotal,
                    DeliveredPageSequenceSha256 = Convert.ToHexString(sequence.GetCurrentHash()).ToLowerInvariant() });
            }
            catch (Exception error) { deliveryFirst = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Read)); }
            finally
            {
                if (frame is not null) CryptographicOperations.ZeroMemory(frame);
                if (page is not null) ProfileLogicalSnapshotCodec.RetirePageBuffers(page);
                foreach (var row in raw) foreach (var cell in row.Values) ProfileLogicalSnapshotCodec.RetireCell(cell);
                raw.Clear();
            }
            if (deliveryFirst is not null) ExceptionDispatchInfo.Capture(deliveryFirst).Throw();
        }
    }

    private static async Task RetireTaskSqlHelperAsync(TaskSqlRead retained, SqliteDataReader? reader,
        SqliteCommand? command, Action<Exception> recordCaller)
    {
        if (reader is not null) try { await retained.Physical.RetireAsync(reader).ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); recordCaller(error); }
        if (command is not null) try { await retained.Physical.RetireAsync(command).ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); recordCaller(error); }
    }
    private static IEnumerable<string> TaskSqlCanonicalOrder(string name)
    {
        var c = TaskSqlIdentifier(name);
        // Raw canonical key ordering is explicit; SQLite BINARY collation can
        // otherwise transcode UTF-16 TEXT before comparison. Numeric ordering
        // remains SQLite's exact INTEGER/REAL order; equal keys are rejected.
        yield return "CASE typeof(" + c + ") WHEN 'null' THEN 0 WHEN 'integer' THEN 1 WHEN 'real' THEN 1 WHEN 'text' THEN 2 WHEN 'blob' THEN 3 END ASC";
        yield return "CASE WHEN typeof(" + c + ") IN ('integer','real') THEN " + c + " END ASC";
        yield return "CASE WHEN typeof(" + c + ") IN ('text','blob') THEN CAST(" + c + " AS BLOB) END ASC";
    }
    // One exact provider-returned array is held by the original physical scope.
    // This memory-only slot grants no source read or allocation authority.
    private sealed class TaskSqlRawInput : IDisposable
    {
        internal byte[]? Bytes;
        public void Dispose()
        {
            if (Bytes is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            Bytes = null; // A failed zero retains this exact array in its preowned scope.
        }
    }
    private static bool TryReadTaskSqlRawLength(SqliteDataReader reader, int ordinal, int lengthOrdinal, out long length)
    {
        length = 0;
        // Non-NULL native kinds avoid the provider's NULL-affinity fallback.
        // The encoded length belongs to this exact row and computed BLOB.
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(byte[]) ||
            reader.IsDBNull(lengthOrdinal) || reader.GetFieldType(lengthOrdinal) != typeof(long)) return false;
        length = reader.GetInt64(lengthOrdinal); return true;
    }
    private static string ReadTaskSqlBoundedText(TaskSqlRead retained, SqliteDataReader reader, int ordinal,
        int lengthOrdinal, int maximumBytes, ProfileLogicalSqlTextEncoding encoding)
    {
        retained.Store.RequireTaskSqlRead(retained);
        if (!TryReadTaskSqlRawLength(reader, ordinal, lengthOrdinal, out var length)) throw new TaskSqlMalformedException();
        if (length is < 0 || length > maximumBytes) throw new TaskSqlCapacityException();
        var input = ProfilePhysicalResourceScope<TaskSqlRawInput>.Create(static () => new TaskSqlRawInput(), retained.Physical);
        Exception? first = null;
        try
        {
            var bytes = input.Value.Bytes = reader.GetFieldValue<byte[]>(ordinal);
            if (bytes.LongLength != length) throw new TaskSqlMalformedException();
            Encoding decoder = encoding switch
            { ProfileLogicalSqlTextEncoding.Utf8 => new UTF8Encoding(false, true),
              ProfileLogicalSqlTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
              ProfileLogicalSqlTextEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true), _ => throw new TaskSqlSchemaException() };
            return decoder.GetString(bytes);
        }
        catch (Exception error)
        {
            first = error; retained.Record(error, TaskSqlClassify(error, ProfileLogicalSqlFault.Schema));
            input.RecordBodyFailure(error); throw;
        }
        finally
        {
            try { input.Dispose(); }
            catch (Exception error) { retained.RecordRetirement(error); if (first is null) throw; }
        }
    }
    private static string TaskSqlIdentifier(string value)
    {
        if (value.Length is < 1 or > 128 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))) throw new TaskSqlSchemaException();
        return "\"" + value + "\"";
    }
    private static ProfileLogicalSqlFault TaskSqlClassify(Exception error, ProfileLogicalSqlFault fallback) => error switch
    { OperationCanceledException => ProfileLogicalSqlFault.Cancelled, TaskSqlCapacityException => ProfileLogicalSqlFault.Capacity,
      TaskSqlMalformedException or DecoderFallbackException => ProfileLogicalSqlFault.Corrupt, TaskSqlSchemaException => ProfileLogicalSqlFault.Schema,
      TaskSqlOwnershipException => ProfileLogicalSqlFault.Ownership, _ => fallback };
    private sealed class TaskSqlCapacityException : Exception { internal TaskSqlCapacityException() : base("Task SQL observation exceeds its finite capacity.") { } }
    private sealed class TaskSqlMalformedException : Exception { internal TaskSqlMalformedException() : base("Task SQL observation is malformed.") { } }
    private sealed class TaskSqlSchemaException : Exception { internal TaskSqlSchemaException() : base("Task SQL source schema is unsupported or incomplete.") { } }
    private sealed class TaskSqlOwnershipException : Exception { internal TaskSqlOwnershipException() : base("The private borrowed task SQL source read is not owned.") { } }
    private static TaskSqlOwnershipException TaskSqlOwnership() => new();

}
