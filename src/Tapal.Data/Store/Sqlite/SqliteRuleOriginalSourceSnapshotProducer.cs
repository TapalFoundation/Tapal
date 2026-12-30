using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IRuleOriginalSourceSnapshotStore, IRuleOriginalSourceReadOwnerIssuer
{
    private const int MaximumSourceSnapshotOwners = 16;
    private readonly object sourceSnapshotGate = new();
    private readonly HashSet<SourceSnapshotOperation> sourceSnapshotOperations = new();
    private readonly HashSet<SourceSnapshotResult> sourceSnapshotResults = new();
    private IRuleOriginalSourceContinuityInspector? sourceSnapshotInspector;
    private bool sourceSnapshotClosing;
    private Task? sourceSnapshotClose;

    /// <summary>Configuration identity only, never a source read or continuity ACK.</summary>
    public void BindRuleOriginalSourceInspector(IRuleOriginalSourceContinuityInspector inspector)
    {
        ArgumentNullException.ThrowIfNull(inspector);
        lock (sourceSnapshotGate)
        {
            if (sourceSnapshotClosing || sourceSnapshotOperations.Count != 0 ||
                sourceSnapshotResults.Count != 0 || options.RequiredExistingProfile is not { } binding ||
                binding != inspector.Binding || !ReferenceEquals(boundRuleOriginalContinuityIssuer, inspector) ||
                (sourceSnapshotInspector is not null && !ReferenceEquals(sourceSnapshotInspector, inspector)))
                throw SourceSnapshotHeld();
            // The same actual coordinator recognizes this exact Data issuer.
            // A nominal selection/context or independently chosen inspector does not.
            inspector.BindSourceReadOwnerIssuer(this);
            sourceSnapshotInspector = inspector;
        }
    }

    // This route produces SQL observations only. Native/doc/blob/output domains
    // remain separately required; no complete-profile capability is issued.
    public RuleOriginalSourceSnapshotOperation StartProfileLogicalSqlRead(ProfileMutationReadLease actualRead,
        Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> actualPageConsumer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(actualPageConsumer);
        var participant = ProfileMutationParticipant ?? throw SourceSnapshotHeld();
        actualRead.RequireCurrentOwnership(participant, this);
        return StartSourceSnapshotCore(cancellationToken, actualRead, actualPageConsumer);
    }

    public ProfileLogicalSqlSection GetObservedProfileSqlSection(RuleOriginalSourceSnapshotResult actualResult)
    {
        lock (sourceSnapshotGate)
        {
            if (actualResult is not SourceSnapshotResult result || !OwnsSourceSnapshotResult(result) ||
                result.Operation.ProfileRead is null) throw SourceSnapshotHeld();
            return result.ProfileSql;
        }
    }

    public RuleOriginalSourceSnapshotOperation StartSourceSnapshot(CancellationToken cancellationToken) =>
    StartSourceSnapshotCore(cancellationToken, null, null);

    private RuleOriginalSourceSnapshotOperation StartSourceSnapshotCore(CancellationToken cancellationToken,
        ProfileMutationReadLease? profileRead,
        Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task>? profilePageConsumer,
        PortableMailCaptureOwner? portableCapture = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sourceSnapshotGate)
        {
            if (sourceSnapshotClosing || sourceSnapshotInspector is not { } inspector ||
                options.RequiredExistingProfile is not { } binding || binding != inspector.Binding ||
                !ReferenceEquals(boundRuleOriginalContinuityIssuer, inspector) ||
                sourceSnapshotOperations.Count >= MaximumSourceSnapshotOwners ||
                sourceSnapshotResults.Count >= MaximumSourceSnapshotOwners) throw SourceSnapshotHeld();
            Task? earlierInitialization;
            lock (selectedInitializationFlightGate)
                earlierInitialization = selectedInitializationFlight?.Producer is { IsCompleted: false } running ? running : null;
            var operation = new SourceSnapshotOperation(this, inspector, binding, earlierInitialization, profileRead, profilePageConsumer, portableCapture);
            sourceSnapshotOperations.Add(operation);
            try { sourceSnapshotResults.Add(operation.Result); }
            catch { sourceSnapshotOperations.Remove(operation); throw; }
            try
            {
                // Run reaches its private start promise before any physical work.
                // Publish the actual task before releasing that start boundary.
                portableCapture?.AdoptSource(operation);
                operation.Producer = RunOriginalSourceSnapshotAsync(operation);
                operation.BodyInvocation.ActualTask = operation.Producer;
                operation.Start.TrySetResult(true);
                return operation;
            }
            catch (Exception error)
            { ProfileMutationDomain.RecordCurrentBodyFailure(error);
                operation.Result.Record(error, RuleOriginalSourceSnapshotFault.Ownership);
                operation.Start.TrySetResult(false);
                if (operation.Producer is not null) return operation;
                sourceSnapshotOperations.Remove(operation); sourceSnapshotResults.Remove(operation.Result);
                throw;
            }
        }
    }

    public bool OwnsSourceReadContext(RuleOriginalSourceReadContext context)
    {
        lock (sourceSnapshotGate)
            return context is SourceSnapshotContext actual && ReferenceEquals(actual.Issuer, this) &&
                ReferenceEquals(actual.Operation.Context, actual) && sourceSnapshotOperations.Contains(actual.Operation) &&
                Volatile.Read(ref actual.Live) != 0 && actual.Operation.Lifecycle is { } life &&
                !life.SafeFileHandle.IsClosed && !life.SafeFileHandle.IsInvalid &&
                actual.Binding == options.RequiredExistingProfile &&
                ReferenceEquals(actual.Operation.Inspector, sourceSnapshotInspector) &&
                ReferenceEquals(boundRuleOriginalContinuityIssuer, actual.Operation.Inspector) &&
                string.Equals(actual.PrivateRulesRoot, actual.Operation.Inspector.PrivateRulesRoot, StringComparison.Ordinal);
    }

    public bool OwnsSourceSnapshotResult(RuleOriginalSourceSnapshotResult result)
    {
        lock (sourceSnapshotGate)
            return result is SourceSnapshotResult actual && ReferenceEquals(actual.Issuer, this) &&
                sourceSnapshotResults.Contains(actual) && actual.Operation.Producer is { IsCompleted: true } &&
                actual.Operation.PhysicalAttemptSettled && Volatile.Read(ref actual.Closed) == 0;
    }

    private async Task RunOriginalSourceSnapshotAsync(SourceSnapshotOperation operation)
    {
        try
        {
            if (operation.ProfileRead is not { } read)
                await RunOriginalSourceSnapshotCoreAsync(operation).ConfigureAwait(false);
            else
            {
                await operation.Start.Task.ConfigureAwait(false);
                var participant = ProfileMutationParticipant ?? throw SourceSnapshotHeld();
                await read.RunRetainedAsync(participant, this, async () =>
                    {
                        await RunOriginalSourceSnapshotCoreAsync(operation).ConfigureAwait(false); return true;
                    }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            operation.Result.Record(error, RuleOriginalSourceSnapshotFault.Ownership);
            operation.ProfileRead?.RecordBodyFailure(error);
        }
        finally
        {
            // Even failed read/start admission settles the exact empty owner.
            // This private driver never joins its encompassing Producer.
            try { await operation.CompletePhysicalFromProducerAsync().ConfigureAwait(false); }
            catch (Exception error) { operation.Result.RecordRetirement(error); }
            operation.BodyInvocation.Settlement.TrySetResult();
        }
    }

    private async Task RunOriginalSourceSnapshotCoreAsync(SourceSnapshotOperation operation)
    {
        var retained = operation.Result;
        SqliteConnection? connection = null; RuleOriginalSourceInspectionLease? inspection = null;
        var previousInvocation = currentSourceSnapshotInvocation.Value;
        operation.BodyInvocation.Parent = previousInvocation;
        if (!await operation.Start.Task.ConfigureAwait(false))
        {
            Volatile.Write(ref retained.PhysicalCloseComplete, 1);
            return;
        }
        try
        {
            currentSourceSnapshotInvocation.Value = operation.BodyInvocation;
            // Capture occurred at admission. This actual initialization needs
            // lifecycle itself, so join it BEFORE acquiring that lifecycle.
            // Its failure is retained, but is not a ban on historical reading.
            if (operation.EarlierInitialization is { } earlier)
                try { await earlier.ConfigureAwait(false); }
                catch (RuleSelectedProfileForwardMigrationKnownException error)
                { retained.Record(error.InnerException ?? error, RuleOriginalSourceSnapshotFault.EarlierInitialization); }
            catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, RuleOriginalSourceSnapshotFault.EarlierInitialization); }
            operation.Lifecycle = await operation.AcquireLifecycleAsync().ConfigureAwait(false);
            operation.LifecycleExecution = operation.Lifecycle.EnterExecution();
            await operation.Physical.AcquireGateAsync().ConfigureAwait(false);
            RequireSelectedProfileFiles();
            // Never await a later initialization from inside the life it needs.
            // The existing life->initializationGate order serializes it here.
            operation.Context = new(this, operation, operation.Binding, operation.Inspector.PrivateRulesRoot);
            Volatile.Write(ref operation.Context.Live, 1);
            try { connection = await OpenOriginalSourceReadConnectionAsync(retained).ConfigureAwait(false); }
            catch (Exception error)
            { ProfileMutationDomain.RecordCurrentBodyFailure(error);
                retained.Record(error, error is SourceSnapshotKeyUnavailableException ?
                    RuleOriginalSourceSnapshotFault.SqlKeyUnavailable : RuleOriginalSourceSnapshotFault.SqlOpen);
                retained.Sql = SourceSqlUnavailable(error is SourceSnapshotKeyUnavailableException ?
                    RuleOriginalSourceSqlFault.MissingKey : RuleOriginalSourceSqlFault.Read);
            }
            // Valid selected layout/lifecycle still admits independently readable
            // native/key/marker facts when SQL key/open was unavailable.
            if (operation.ProfileRead is null)
            {
                try
                {
                    inspection = await operation.Physical.AcquireInspectionAsync(operation.Context).ConfigureAwait(false);
                    if (inspection is null || !ReferenceEquals(inspection.Inspector, operation.Inspector) ||
                        !ReferenceEquals(inspection.Context, operation.Context) ||
                        !operation.Inspector.OwnsSourceInspectionLease(inspection)) throw SourceSnapshotHeld();
                    try { AdoptFacts(await operation.Physical.ReadInspectionAsync(inspection).ConfigureAwait(false)); }
                    catch (RuleOriginalSourceInspectionKnownException error)
                    {
                        AdoptFacts(error.Facts);
                        retained.Record(error.Facts.FirstFailure ?? error.InnerException ?? error,
                            RuleOriginalSourceSnapshotFault.SourceInspection);
                    }
                    catch (Exception error)
                    { ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(inspection.FirstFailure ?? error, RuleOriginalSourceSnapshotFault.SourceInspection); }
                }
                catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, RuleOriginalSourceSnapshotFault.SourceInspection); }
            }
            // The physical inspection lease still holds actual native exclusion.
            // No concurrent writer shares this readonly connection/lifecycle.
            if (connection is not null)
                try
                {
                if (operation.ProfileRead is not null)
                await ReadProfileAndRulesSqlAsync(operation, connection).ConfigureAwait(false);
                else await ReadOriginalSourceSqlSnapshotAsync(connection, actual =>
                    {
                        retained.Sql = actual; // Plain first-known storage BEFORE encoding/callback/cleanup.
                    }, CancellationToken.None).ConfigureAwait(false);
                }
            catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, RuleOriginalSourceSnapshotFault.SqlSnapshot); }
        }
        catch (Exception error)
        { ProfileMutationDomain.RecordCurrentBodyFailure(error);
            retained.Record(error, RuleOriginalSourceSnapshotFault.Ownership);
            if (retained.Sql.ReadState == RuleOriginalSourceSqlReadState.Unobserved)
                retained.Sql = SourceSqlUnavailable(RuleOriginalSourceSqlFault.Ownership);
        }
        finally
        {
            retained.PhysicalRetirementAttempted = true;
            // Genuine Source2 physical retirement gates the entire final SQL
            // child/connection/context/gate close. Historical read A is separate.
            try { await operation.Physical.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); }
            try { operation.RetireLifecycleExecution(); }
            catch (Exception error) { operation.Physical.RecordRetirementFailure(error); }
            try { currentSourceSnapshotInvocation.Value = previousInvocation; }
            catch (Exception error) { operation.Physical.RecordRetirementFailure(error); }
            // The actual producer execution/reset has retired before the lower
            // composite may join the same guarded owner. B keeps its exact field.
            try { await operation.CompletePhysicalFromProducerAsync().ConfigureAwait(false); }
            catch (Exception error) { retained.RecordRetirement(error); }
        }
        // No Ready/current-epoch/native/terminal publication occurs. A strict
        // actual snapshot remains retained even if finite encoding later fails.
        try { retained.EnsureFrame(); }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, RuleOriginalSourceSnapshotFault.Encoding); }

        void AdoptFacts(RuleOriginalSourceContinuityFacts facts)
        {
            if (facts is null || !ReferenceEquals(facts.Inspector, operation.Inspector) ||
                !ReferenceEquals(facts.Context, operation.Context) || !operation.Inspector.OwnsSourceInspectionFacts(facts) ||
                retained.ContinuityFacts is not null) throw SourceSnapshotHeld();
            retained.ContinuityFacts = facts; // Adopt exact issued buffers before propagating known failure.
            retained.RecordIfPresent(facts.FirstFailure, RuleOriginalSourceSnapshotFault.SourceInspection);
        }
    }

    private async Task ReadProfileAndRulesSqlAsync(SourceSnapshotOperation operation, SqliteConnection connection)
    {
        var retained = operation.Result;
        SqliteTransaction? transaction = null; ProfileSqlBorrowedRead? logical = null;
        RuleOriginalSourceSqlSnapshot? rulesCandidate = null; Exception? first = null;
        try
        {
            var read = operation.ProfileRead ?? throw SourceSnapshotHeld();
            read.RequireCurrentOwnership(ProfileMutationParticipant ?? throw SourceSnapshotHeld(), this);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            await ReadOriginalSourceSqlSnapshotCoreAsync(connection, transaction,
                value =>
                {
                    rulesCandidate = value; operation.PortableCapture?.AdoptRulesCandidate(value);
                    if (value.ReadState != RuleOriginalSourceSqlReadState.Complete) retained.Sql = value;
                },
                CancellationToken.None, commitRead: false,
                retainPending: value => retained.Sql = value).ConfigureAwait(false);
            logical = BindProfileLogicalSqlRead(operation.Context ?? throw SourceSnapshotHeld(),
                connection, transaction, operation.ProfilePageConsumer ?? throw SourceSnapshotHeld());
            operation.PortableCapture?.BindLogicalRead(logical);
            try { await ReadProfileLogicalSqlAsync(logical, CancellationToken.None).ConfigureAwait(false); }
            finally
            {
                // These exact first-known facts are adopted BEFORE transaction
                // or helper retirement. Only P1 performs the one read commit.
                retained.ProfileSql = logical.Known;
                retained.ProfileReadCommitKnown = logical.ReadCommitKnown;
                operation.PortableCapture?.AdoptRulesCandidate(rulesCandidate);
                if (logical.ReadCommitKnown && rulesCandidate is not null) retained.Sql = rulesCandidate;
            }
        }
        catch (Exception error)
        {
            first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error);
            retained.Record(error, RuleOriginalSourceSnapshotFault.SqlSnapshot);
        }
        finally
        {
            if (transaction is not null)
            try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; retained.RecordRetirement(error); }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static RuleOriginalSourceSqlSnapshot SourceSqlUnavailable(RuleOriginalSourceSqlFault fault) =>
        RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(RuleOriginalSourceSqlReadState.Unavailable,
            null, null, null, null, null, fault, Array.Empty<RuleOriginalSourceSqlRow>());
    private static InvalidOperationException SourceSnapshotHeld() => new("Rules source snapshot ownership is held.");

    public Task CloseSourceSnapshotReadsAsync()
    {
        RequireNotCurrentSourceSnapshotProducer();
        RequireNotCurrentPortableMailProducer();
        lock (sourceSnapshotGate)
        {
            if (sourceSnapshotClose is not null) return sourceSnapshotClose;
            var operations = sourceSnapshotOperations.ToArray(); var results = sourceSnapshotResults.ToArray();
            var portable = portableMailCaptures.ToArray();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            sourceSnapshotClose = CloseSourceSnapshotsAsync(start.Task, operations, results, portable);
            sourceSnapshotClosing = true; start.TrySetResult(true);
            return sourceSnapshotClose;
        }
    }
    private static async Task CloseSourceSnapshotsAsync(Task start,
        SourceSnapshotOperation[] operations, SourceSnapshotResult[] results, PortableMailCaptureOwner[] portable)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        foreach (var capture in portable)
            try { await capture.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        foreach (var operation in operations)
            try { await operation.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= operation.Result.FirstFailure ?? error; }
        foreach (var result in results)
            try { await result.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= result.FirstFailure ?? error; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    private void ForgetSourceOperation(SourceSnapshotOperation operation)
    { lock (sourceSnapshotGate) sourceSnapshotOperations.Remove(operation); }
    private void ForgetSourceResult(SourceSnapshotResult result)
    { lock (sourceSnapshotGate) sourceSnapshotResults.Remove(result); }

    private sealed class SourceSnapshotContext(SqliteLocalMailStore owner, SourceSnapshotOperation operation,
        RuleContinuityProfileBinding binding, string rulesRoot) : RuleOriginalSourceReadContext(owner, binding, rulesRoot)
    {
        internal readonly SourceSnapshotOperation Operation = operation;
        internal int Live;
        public override bool IsCurrentlyOwned => owner.OwnsSourceReadContext(this);
    }
}
