using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Existing-only inventory under this store's genuine paused mail read. The
    // root is derived internally; no arbitrary path, repair, second connection,
    // recovery database portability or complete-profile permission is admitted.
    public ProfileRecoveryRootCapture ReserveProfileRecoveryRootCapture(ProfileMutationReadLease actualRead,
        ProfileManagedBlobSourceRead.CensusBudget budget)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(budget);
        var participant = ProfileMutationParticipant ?? throw RecoveryHeld();
        actualRead.RequireCurrentOwnership(participant, this);
        if (options.RequiredExistingProfile is null) throw RecoveryHeld();
        var parent = Path.GetDirectoryName(options.DatabasePath) ?? throw RecoveryHeld();
        var actual = new ProfileRecoveryRootCapture(this, participant, actualRead, Path.Combine(parent, "recovery"));
        try
        {
            actualRead.RetainPhysicalOwner(actual); // Before actual census reservation and all native factories.
            actual.Prepare(budget);
            return actual;
        }
        catch (Exception error)
        {
            actualRead.RecordBodyFailure(error);
            actual.FinishPreparation();
            actual.StartClose(); // Real cached child remains held even when no operation returns.
            throw;
        }
    }

    private static InvalidOperationException RecoveryHeld() => new("The actual paused recovery source is held.");

    public sealed partial class ProfileRecoveryRootCapture : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly SqliteLocalMailStore store;
        private readonly IProfileMutationParticipant participant;
        private readonly ProfileMutationReadLease read;
        private readonly string root;
        private readonly TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private ProfileManagedBlobSourceRead.Census? census;
        private Task? outerRunner, bodyRunner;
        private Exception? firstBody, firstRetirement;
        private bool sealedBody;
        private static readonly AsyncLocal<RecoveryFrame?> current = new();
        private sealed class RecoveryFrame(ProfileRecoveryRootCapture owner, RecoveryFrame? previous)
        {
            internal readonly ProfileRecoveryRootCapture Owner = owner;
            internal readonly RecoveryFrame? Previous = previous;
            internal bool Live;
        }
        internal ProfileRecoveryRootCapture(SqliteLocalMailStore store, IProfileMutationParticipant participant,
            ProfileMutationReadLease read, string root)
        {
            this.store = store; this.participant = participant; this.read = read; this.root = root;
            closeRunner = CloseAsync(); // Actual blocked physical close before the source reservation.
        }
        internal void Prepare(ProfileManagedBlobSourceRead.CensusBudget budget)
        {
            try { census = ProfileManagedBlobSourceRead.ReserveCensus(root, budget, ObserveBody, ObserveRetirement); }
            finally { prepared.TrySetResult(); }
        }
        internal void FinishPreparation() => prepared.TrySetResult();
        private void ObserveBody(Exception error)
        { lock (gate) firstBody ??= error; read.RecordBodyFailure(error); }
        private void ObserveRetirement(Exception error)
        {
            Exception? body; lock (gate) { firstRetirement ??= error; body = firstBody; }
            if (body is not null) read.RecordBodyFailure(body);
            read.RecordRetirementFailure(error);
        }

        // Each callback is awaited while its actual native leaf/stream and
        // LeafResources remain owned. Facts and returned lengths grant no access.
        public Task<ProfileManagedBlobSourceRead.CensusObservation> RunAsync(
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> actualBorrowedConsumer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(actualBorrowedConsumer);
            read.RequireCurrentOwnership(participant, store);
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource start; Task<ProfileManagedBlobSourceRead.CensusObservation> actual;
            lock (gate)
            {
                if (sealedBody || outerRunner is not null) throw RecoveryHeld();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunOuterAsync(start.Task, actualBorrowedConsumer, cancellationToken); outerRunner = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ProfileManagedBlobSourceRead.CensusObservation> RunOuterAsync(Task start,
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> consumer, CancellationToken token)
        {
            Exception? first = null; ProfileManagedBlobSourceRead.CensusObservation? result = null;
            try
            {
                await start.ConfigureAwait(false);
                result = await read.RunRetainedAsync(participant, store,
                    () => BeginBody(consumer, token), token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            try { await DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { ObserveRetirement(error); first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw RecoveryHeld();
        }
        private Task<ProfileManagedBlobSourceRead.CensusObservation> BeginBody(
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> consumer, CancellationToken token)
        {
            TaskCompletionSource start; Task<ProfileManagedBlobSourceRead.CensusObservation> actual;
            lock (gate)
            {
                if (sealedBody || bodyRunner is not null) throw RecoveryHeld();
                var frame = new RecoveryFrame(this, current.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, consumer, token); bodyRunner = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ProfileManagedBlobSourceRead.CensusObservation> ProduceAsync(RecoveryFrame frame, Task start,
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> consumer, CancellationToken token)
        {
            var previous = current.Value; Exception? first = null;
            ProfileManagedBlobSourceRead.CensusObservation? result = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame;
                var actualCensus = census ?? throw RecoveryHeld();
                if (historical is { Phased: true } actualHistorical)
                    result = await actualCensus.RunRetainedPassesAsync(actualHistorical.PassCount,
                        actualHistorical.CapturePhaseLeafAsync, actualHistorical.CompletePassAsync, actualHistorical.RunPassAsync, token).ConfigureAwait(false);
                else
                {
                    result = await actualCensus.RunAsync(consumer, token).ConfigureAwait(false);
                    if (historical is { } unboundHistorical) await unboundHistorical.FinishActualCensusAsync(token).ConfigureAwait(false);
                }
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                frame.Live = false;
                try { current.Value = previous; }
                catch (Exception error) { ObserveRetirement(error); first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw RecoveryHeld();
        }
        public void RequireNotCurrentProducer()
        {
            for (var frame = current.Value; frame is not null; frame = frame.Previous)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw RecoveryHeld();
            census?.RequireNotCurrentProducer();
        }
        internal void StartClose() { lock (gate) sealedBody = true; closeStart.TrySetResult(); }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(); StartClose(); return new(closed.Task);
        }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); await prepared.Task.ConfigureAwait(false);
                Task? actual; lock (gate) actual = bodyRunner;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch (Exception) { /* Raw A held before B. */ }
                if (census is { } child) try { await child.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first = error; ObserveRetirement(error); }
                if (historical is { } actualHistorical)
                    try { await actualHistorical.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception failure) { first ??= failure; ObserveRetirement(failure); }
                lock (gate) first ??= firstRetirement;
            }
            catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
    }
}
