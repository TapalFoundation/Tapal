using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Configured finite Rules-observation projector. Trusted composition supplies
/// the actual source issuer once. A parsed snapshot/alternate request issuer is
/// not admitted. This never writes native/SQL/marker or closes its borrowed Data
/// result inside that result's own consumer. Full profile export is separate.
/// </summary>
public sealed class RuleOriginalSourceArchiveProjection : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly IRuleOriginalSourceSnapshotStore sourceStore;
    private readonly RuleContinuityProfileBinding binding;
    private readonly HashSet<ProjectionOperation> operations = new(16);
    private readonly HashSet<ProjectionResult> results = new(16);
    private readonly HashSet<ExportEntry> exports = new(64);
    private bool closing;
    private Task? close;
    private static readonly AsyncLocal<ProjectionResult?> currentConsumer = new();

    public RuleOriginalSourceArchiveProjection(IRuleOriginalSourceSnapshotStore configuredSourceStore,
        RuleContinuityProfileBinding configuredBinding)
    {
        sourceStore = configuredSourceStore ?? throw new ArgumentNullException(nameof(configuredSourceStore));
        binding = configuredBinding ?? throw new ArgumentNullException(nameof(configuredBinding));
    }

    public ProjectionOperation StartProjection(RuleOriginalSourceSnapshotResult exactSource,
        long exportedAtUnixMilliseconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exactSource); cancellationToken.ThrowIfCancellationRequested();
        RequireActualSource(exactSource);
        lock (gate)
        {
            if (closing || operations.Count >= 16 || results.Count >= 16) throw Held();
            var operation = new ProjectionOperation(this, exactSource, exportedAtUnixMilliseconds);
            operations.Add(operation);
            try { results.Add(operation.Result); }
            catch { operations.Remove(operation); throw; }
            try
            {
                operation.Producer = ProduceAsync(operation); // blocked on retained Start
                operation.Start.TrySetResult(true);
                return operation;
            }
            catch (Exception error)
            {
                operation.Result.Record(error);
                if (operation.Producer is not null) { operation.Start.TrySetResult(true); return operation; }
                operation.Start.TrySetResult(false); operations.Remove(operation); results.Remove(operation.Result);
                throw;
            }
        }
    }
    private void RequireActualSource(RuleOriginalSourceSnapshotResult source)
    {
        if (!ReferenceEquals(source.Issuer, sourceStore) || source.ExpectedBinding != binding ||
            !sourceStore.OwnsSourceSnapshotResult(source)) throw Held();
    }
    public bool OwnsProjectionResult(ProjectionResult result)
    {
        lock (gate) return ReferenceEquals(result.Owner, this) && results.Contains(result) &&
            result.Operation.Producer is { IsCompleted: true } && result.HasRetainedSql && !result.Closed &&
            ReferenceEquals(result.Operation.Source.Issuer, sourceStore) && result.Operation.Source.ExpectedBinding == binding;
    }
    private bool CanAdmitConsumer(ProjectionResult result)
    { lock (gate) return !closing && OwnsProjectionResult(result); }
    private async Task ProduceAsync(ProjectionOperation operation)
    {
        if (!await operation.Start.Task.ConfigureAwait(false)) return;
        var retained = operation.Result;
        // Historical first source failure precedes any new projection work.
        retained.RecordIfPresent(operation.Source.FirstFailure);
        Task<RuleContinuitySourceArchiveSet>? actualConsumer = null;
        try
        {
            RequireActualSource(operation.Source);
            // The operation and result/copy slots already exist before this
            // actual retained consumer can copy or encode any borrowed bytes.
            actualConsumer = operation.Source.RunRetainedExportUseAsync(observation =>
            {
                RequireActualSource(operation.Source);
                if (observation.ExpectedBinding != binding) throw Held();
                var ownedObservation = retained.CopyBorrowedInputs(observation);
                var known = RuleContinuityWholeMarkerCodec.CaptureArchivedSourceSnapshot(ownedObservation, operation.ExportedAt);
                retained.Frame = known; // retain actual complete data BEFORE returning/cleanup
                return Task.FromResult(known);
            }, CancellationToken.None);
            await actualConsumer.ConfigureAwait(false);
        }
        catch (Exception error) { retained.Record(operation.Source.FirstFailure ?? error); throw; }
        finally
        {
            // Assignment of the actual task is plain pre-await storage. Even
            // an outer publication/encoding fault cannot skip its real join.
            if (actualConsumer is not null)
                try { await actualConsumer.ConfigureAwait(false); }
                catch (Exception error) { retained.Record(operation.Source.FirstFailure ?? error); }
            retained.RecordIfPresent(operation.Source.FirstFailure);
        }
    }

    /// <summary>
    /// Actual bounded Rules-observation envelope writer. Requires this exact
    /// issued result registry; data parsing alone cannot construct this input.
    /// Passed output transfers only after a successfully retained operation.
    /// The explicit user recovery key is borrowed until producer settlement.
    /// </summary>
    public ProfileTransferOperation<ProfileTransferAcknowledgement> StartRulesObservationEnvelopeExport(
        ProjectionResult exactResult, ProfileTransferOwnedFile ownedEmptyOutput,
        ProfileTransferKey borrowedUserRecoveryKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownedEmptyOutput); ArgumentNullException.ThrowIfNull(borrowedUserRecoveryKey);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (closing || exports.Count >= 64 || !OwnsProjectionResult(exactResult) || !exactResult.HasCanonicalCohort) throw Held();
            var entry = new ExportEntry(exactResult, ownedEmptyOutput, borrowedUserRecoveryKey);
            exports.Add(entry); // private completion item exists BEFORE producer creation
            try
            {
                entry.Operation = new ProfileTransferOperation<ProfileTransferAcknowledgement>(
                    () => RunExportAsync(entry), static _ => ValueTask.CompletedTask);
                entry.Retirement = RetireExportEntryAsync(entry);
                entry.Start.TrySetResult(true); return entry.Operation;
            }
            catch (Exception error)
            {
                if (entry.Operation is not null)
                { entry.InitialFailure = error; entry.Start.TrySetResult(true); return entry.Operation; }
                exports.Remove(entry); entry.Start.TrySetResult(false); throw;
            }
        }
    }
    private async Task<ProfileTransferAcknowledgement> RunExportAsync(ExportEntry entry)
    {
        if (!await entry.Start.Task.ConfigureAwait(false)) throw Held();
        Exception? first = entry.Result.FirstFailure;
        ProfileTransferAcknowledgement? known = null;
        try
        {
            if (entry.InitialFailure is { } admissionError) ExceptionDispatchInfo.Capture(admissionError).Throw();
            known = await entry.Result.RunRetainedUseAsync(async data =>
            {
                // Do all complete payload/catalog/manifest checks BEFORE actual
                // staging or output writing. Configured epoch is not SQL epoch.
                if (!OwnsProjectionResult(entry.Result) || data.Source.ExpectedBinding != binding ||
                    data.CanonicalByteCount > RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes ||
                    data.Source.Sql.MaximumObservedRosterFormat is not { } format ||
                    data.Source.Sql.ObservedCatalogSha256 is null) throw Held();
                var source = new ProfileTransferSourceBinding(binding.InstallationId, binding.ProfileFingerprint,
                    binding.DatabaseEpoch, format + 93, data.Source.ExportedAtUnixMilliseconds);
                var item = new ProfileTransferItem(data.Sha256, ProfileTransferPayloadKind.SourceSnapshotObservations,
                    1, data.CanonicalByteCount, data.Sha256);
                var manifest = new ProfileTransferManifest(source, new[] { item });
                ProfileTransferManifestCodec.Validate(manifest);
                FileStream? stage = null; ProfileTransferOwnedFile? sourceFile = null;
                ProfileTransferOperation<ProfileTransferAcknowledgement>? actualWriter = null;
                ProfileTransferAcknowledgement? byteFact = null; Exception? localFirst = null;
                try
                {
                    stage = ProfileTransferEnvelopeWire.CreatePrivateStage();
                    await ProfileTransferEnvelopeWire.WriteAsync(stage, data.Bytes).ConfigureAwait(false);
                    await stage.FlushAsync(CancellationToken.None).ConfigureAwait(false); stage.Position = 0;
                    sourceFile = ProfileTransferOwnedFile.TakeOwnership(stage); stage = null;
                    var sources = new ProfileTransferSourceSet(new[] { new ProfileTransferSourceItem(item, sourceFile) });
                    // E7 stores its actual producer before launch; retain the
                    // encompassing operation before any later caller callback.
                    actualWriter = ProfileTransferEnvelopeCodec.StartWrite(manifest, sources, entry.Output,
                        entry.Key, CancellationToken.None);
                    try { byteFact = await actualWriter.TakeResultAsync().ConfigureAwait(false); }
                    catch (ProfileTransferKnownFactException error) { byteFact = error.Known; localFirst ??= error.InnerException ?? error; }
                }
                catch (Exception error) { localFirst ??= error; }
                finally
                {
                    if (actualWriter is not null)
                        try { await actualWriter.DisposeAsync().ConfigureAwait(false); }
                        catch (ProfileTransferKnownFactException error) { byteFact ??= error.Known; localFirst ??= error.InnerException ?? error; }
                        catch (Exception error) { localFirst ??= error; }
                    if (sourceFile is not null)
                        try { await sourceFile.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { localFirst ??= error; }
                    if (stage is not null)
                        try { await stage.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { localFirst ??= error; }
                    try { await entry.Output.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { localFirst ??= error; }
                }
                if (localFirst is not null)
                {
                    if (byteFact is not null) throw new ProfileTransferKnownFactException(byteFact, localFirst);
                    ExceptionDispatchInfo.Capture(localFirst).Throw();
                }
                return byteFact ?? throw Held();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ProfileTransferKnownFactException error) { known = error.Known; first ??= error.InnerException ?? error; }
        catch (Exception error) { first ??= error; }
        finally
        {
            try { await entry.Output.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (first is not null) entry.Result.Record(first);
        }
        if (first is not null)
        {
            if (known is not null) throw new ProfileTransferKnownFactException(known, first);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        return known ?? throw Held();
    }

    private async Task RetireExportEntryAsync(ExportEntry entry)
    {
        await entry.Start.Task.ConfigureAwait(false);
        if (entry.Operation is { } actual)
            try { await actual.ProducerSettlement.ConfigureAwait(false); }
            catch (ProfileTransferKnownFactException error) { entry.Result.Record(error.InnerException ?? error); }
            catch (Exception error) { entry.Result.Record(error); }
        // Actual enclosing producer has settled, not just its inner consumer.
        lock (gate) exports.Remove(entry);
    }

    public ValueTask DisposeAsync()
    {
        if (currentConsumer.Value is { } active && ReferenceEquals(active.Owner, this)) throw Held();
        lock (gate)
        {
            if (close is not null) return new(close);
            var ops = operations.ToArray(); var writes = exports.ToArray(); var owned = results.ToArray();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            close = CloseAsync(start.Task, ops, writes, owned); closing = true; start.TrySetResult(true); return new(close);
        }
    }
    private static async Task CloseAsync(Task start, ProjectionOperation[] operations, ExportEntry[] writes, ProjectionResult[] results)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        foreach (var op in operations)
            try { await op.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= op.Result.FirstFailure ?? error; }
        // Join actual export/copy/E7 producers before retiring their result data.
        foreach (var write in writes)
            if (write.Operation is { } actual)
                try { await actual.DisposeAsync().ConfigureAwait(false); }
                catch (ProfileTransferKnownFactException error) { first ??= write.Result.FirstFailure ?? error.InnerException ?? error; }
                catch (Exception error) { first ??= write.Result.FirstFailure ?? error; }
        foreach (var write in writes)
            if (write.Retirement is { } retirement)
                try { await retirement.ConfigureAwait(false); } catch (Exception error) { first ??= write.Result.FirstFailure ?? error; }
        foreach (var result in results)
            try { await result.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= result.FirstFailure ?? error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private sealed class ExportEntry(ProjectionResult result, ProfileTransferOwnedFile output, ProfileTransferKey key)
    {
        internal readonly ProjectionResult Result = result;
        internal readonly ProfileTransferOwnedFile Output = output;
        internal readonly ProfileTransferKey Key = key;
        internal readonly TaskCompletionSource<bool> Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ProfileTransferOperation<ProfileTransferAcknowledgement>? Operation;
        internal Task? Retirement;
        internal Exception? InitialFailure;
    }

    public sealed class ProjectionOperation : IAsyncDisposable
    {
        private readonly object gate = new();
        internal readonly RuleOriginalSourceArchiveProjection Owner;
        internal readonly RuleOriginalSourceSnapshotResult Source;
        internal readonly long ExportedAt;
        internal readonly ProjectionResult Result;
        internal readonly TaskCompletionSource<bool> Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Producer;
        private bool closing, taken, transferred;
        private Task<ProjectionResult>? take;
        private Task? close;
        internal ProjectionOperation(RuleOriginalSourceArchiveProjection owner, RuleOriginalSourceSnapshotResult source, long time)
        { Owner = owner; Source = source; ExportedAt = time; Result = new(owner, this); }
        public Task ProducerSettlement => Producer ?? throw Held();
        public Task<ProjectionResult> TakeResultAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (closing || taken || Producer is null) throw Held();
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                take = TakeAsync(start.Task); taken = true; start.TrySetResult(true); return take;
            }
        }
        private async Task<ProjectionResult> TakeAsync(Task start)
        {
            await start.ConfigureAwait(false);
            try { await Producer!.ConfigureAwait(false); } catch (Exception error) { Result.Record(Source.FirstFailure ?? error); }
            if (!Owner.OwnsProjectionResult(Result))
            { if (Result.FirstFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw(); throw Held(); }
            lock (gate) transferred = true;
            if (Result.FirstFailure is OutOfMemoryException fatal) throw new RuleOriginalSourceArchiveKnownException(Result, fatal);
            return Result;
        }
        public ValueTask DisposeAsync()
        {
            if (ReferenceEquals(currentConsumer.Value, Result)) throw Held();
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = CloseAsync(start.Task, take); closing = true; start.TrySetResult(true); return new(close);
            }
        }
        private async Task CloseAsync(Task start, Task? admittedTake)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            if (Producer is { } producer) try { await producer.ConfigureAwait(false); } catch (Exception error) { first = Result.FirstFailure ?? error; }
            if (admittedTake is not null)
                try { await admittedTake.ConfigureAwait(false); }
                catch (RuleOriginalSourceArchiveKnownException error) { first ??= Result.FirstFailure ?? error.InnerException ?? error; }
                catch (Exception error) { first ??= Result.FirstFailure ?? error; }
            bool claimed; lock (gate) claimed = transferred;
            if (!claimed) try { await Result.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= Result.FirstFailure ?? error; }
            lock (Owner.gate) Owner.operations.Remove(this);
            first ??= Result.FirstFailure; if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    public sealed class ProjectionResult : IAsyncDisposable
    {
        private readonly object gate = new();
        internal readonly RuleOriginalSourceArchiveProjection Owner;
        internal readonly ProjectionOperation Operation;
        internal RuleContinuitySourceArchiveSet? Frame;
        internal bool Closed;
        private Exception? firstFailure;
        private bool closing;
        private int active;
        private TaskCompletionSource<bool>? drain;
        private Task? close;
        private readonly SemaphoreSlim serial = new(1,1);
        private RuleOriginalSourceSqlSnapshot? retainedSql;
        private byte[]? copiedSql, copiedEncryptedMarker, copiedCanonicalMarker, copiedAnchor;
        public RuleOriginalSourceSqlSnapshot? RetainedSql => retainedSql;
        public bool HasRetainedSql => retainedSql is not null;
        public bool HasCanonicalCohort => Frame is not null;
        internal RuleOriginalSourceSnapshotObservation CopyBorrowedInputs(RuleOriginalSourceSnapshotObservation actual)
        {
            // This record/copy owner is registered before the live consumer. Keep
            // complete known SQL even when a later native copy/encoding faults.
            retainedSql = actual.Sql;
            if (actual.SqlCanonicalBytes.Length is < 1 or > RuleOriginalSourceSqlSnapshotCodec.MaximumBytes ||
                (actual.Continuity?.MarkerEnvelopeBytes.Length ?? 0) > RuleContinuityWholeMarkerEnvelope.MaximumBytes ||
                (actual.Continuity?.AuthenticatedMarkerCanonicalBytes.Length ?? 0) > RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes ||
                (actual.Continuity?.AnchorCanonicalBytes.Length ?? 0) > RuleContinuityAnchorCodec.MaximumUtf8Bytes) throw Held();
            copiedSql = actual.SqlCanonicalBytes.ToArray();
            RuleOriginalSourceContinuityObservation? copiedNative = null;
            if (actual.Continuity is { } n)
            {
                copiedEncryptedMarker = n.MarkerEnvelopeBytes.ToArray();
                copiedCanonicalMarker = n.AuthenticatedMarkerCanonicalBytes.ToArray();
                copiedAnchor = n.AnchorCanonicalBytes.ToArray();
                copiedNative = n with { MarkerEnvelopeBytes = copiedEncryptedMarker,
                    AuthenticatedMarkerCanonicalBytes = copiedCanonicalMarker, AnchorCanonicalBytes = copiedAnchor };
            }
            return actual with { SqlCanonicalBytes = copiedSql, Continuity = copiedNative };
        }
        internal ProjectionResult(RuleOriginalSourceArchiveProjection owner, ProjectionOperation operation)
        { Owner = owner; Operation = operation; }
        public Exception? FirstFailure { get { lock (gate) return firstFailure; } }
        internal void Record(Exception error) { lock (gate) firstFailure ??= error; }
        internal void RecordIfPresent(Exception? error) { if (error is not null) Record(error); }
        public Task<T> RunRetainedUseAsync<T>(Func<RuleContinuitySourceArchiveSet,Task<T>> consumer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(consumer); cancellationToken.ThrowIfCancellationRequested();
            if (currentConsumer.Value is not null || !Owner.CanAdmitConsumer(this)) throw Held();
            lock (gate)
            {
                if (closing || Closed || Frame is null || active >= 64) throw Held();
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var actual = ConsumeAsync(start.Task, consumer); active++; start.TrySetResult(true); return actual;
            }
        }
        private async Task<T> ConsumeAsync<T>(Task start, Func<RuleContinuitySourceArchiveSet,Task<T>> consumer)
        {
            await start.ConfigureAwait(false); var previous = currentConsumer.Value; var serialHeld = false;
            Exception? first = null; T value = default!;
            try
            {
                await serial.WaitAsync(CancellationToken.None).ConfigureAwait(false); serialHeld = true;
                currentConsumer.Value = this;
                if (!Owner.OwnsProjectionResult(this)) throw Held();
                value = await consumer(Frame!).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; Record(error); }
            finally
            {
                currentConsumer.Value = previous;
                if (serialHeld) try { serial.Release(); } catch (Exception error) { first ??= error; Record(error); }
                lock (gate) { active--; if (active == 0 && closing) drain?.TrySetResult(true); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return value;
        }
        public ValueTask DisposeAsync()
        {
            if (ReferenceEquals(currentConsumer.Value, this)) throw Held();
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var debt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = CloseAsync(start.Task, debt.Task); closing = true; drain = debt;
                if (active == 0) debt.TrySetResult(true); start.TrySetResult(true); return new(close);
            }
        }
        private async Task CloseAsync(Task start, Task debt)
        {
            await start.ConfigureAwait(false);
            if (Operation.Producer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception error) { Record(Operation.Source.FirstFailure ?? error); }
            await debt.ConfigureAwait(false);
            var frame = Frame; Frame = null;
            if (frame is not null)
                try { RuleContinuityWholeMarkerCodec.RetireSourceArchiveBuffers(frame); } catch (Exception error) { Record(error); }
            ZeroOwned(ref copiedSql); ZeroOwned(ref copiedEncryptedMarker); ZeroOwned(ref copiedCanonicalMarker); ZeroOwned(ref copiedAnchor);
            try { serial.Dispose(); } catch (Exception error) { Record(error); }
            lock (gate) Closed = true;
            lock (Owner.gate) Owner.results.Remove(this);
            if (FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private void ZeroOwned(ref byte[]? slot)
        {
            var actual = slot; slot = null;
            if (actual is not null) try { CryptographicOperations.ZeroMemory(actual); } catch (Exception error) { Record(error); }
        }
    }
    private static InvalidOperationException Held() => new("Rules source archive ownership or complete capacity is held.");
}

public sealed class RuleOriginalSourceArchiveKnownException : Exception
{
    internal RuleOriginalSourceArchiveKnownException(RuleOriginalSourceArchiveProjection.ProjectionResult actualResult, Exception first)
        : base("The actual Rules archive data is retained but projection is held.", first) { Result = actualResult; }
    public RuleOriginalSourceArchiveProjection.ProjectionResult Result { get; }
}
