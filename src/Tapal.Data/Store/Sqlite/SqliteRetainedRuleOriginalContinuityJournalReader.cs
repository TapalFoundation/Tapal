using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Created only inside the original producer after its actual existing
    // connection/lifecycle admission. No public reader factory or new lease.
    private sealed class RetainedRuleOriginalContinuityJournalReader(SqliteConnection connection)
        : IRetainedRuleOriginalContinuityJournalReader, IAsyncDisposable
    {
        private const int MaximumAdmittedReads = 1025;
        private readonly object gate = new();
        private readonly SemaphoreSlim readGate = new(1, 1);
        private readonly Dictionary<long, ReadAdmission> reads = new();
        private long nextRead;
        private long nextWriter;
        private long writerPhase;
        private bool closing;
        private Task? closeTask;
        private Exception? firstFailure;

        private sealed class ReadAdmission(long id)
        {
            internal long Id { get; } = id;
            internal TaskCompletionSource<bool> Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task<RuleOriginalExecutionObservation>? Actual;
            internal Task? Retirement;
            internal Exception? SetupFailure;
        }

        internal Exception? FirstFailure { get { lock (gate) return firstFailure; } }
        private void Record(Exception error) { lock (gate) firstFailure ??= error; }
        internal void ThrowIfFaulted()
        {
            if (FirstFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        }

        public Task<RuleOriginalExecutionObservation> ObserveAsync(
            RuleOriginalExecutionObservationRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (closing || writerPhase != 0 || firstFailure is not null || reads.Count >= MaximumAdmittedReads)
                    throw new InvalidOperationException("Retained original journal read admission is held.");
                var admission = new ReadAdmission(checked(++nextRead));
                reads.Add(admission.Id, admission);
                try
                {
                    // The incomplete start promise prevents physical access until
                    // the actual Task and its retirement are retained by identity.
                    var actual = RunReadAsync(admission, request, cancellationToken);
                    admission.Actual = actual;
                    admission.Retirement = RetireWhenCompletedAsync(admission, actual);
                    admission.Start.TrySetResult(true);
                    return actual;
                }
                catch (Exception error)
                {
                    firstFailure ??= error;
                    admission.SetupFailure = error;
                    admission.Start.TrySetResult(false);
                    // A post-creation setup failure keeps the actual Task in the
                    // dictionary. Close explicitly joins it even if retirement
                    // task setup failed. No physical read has been released.
                    if (admission.Actual is null) reads.Remove(admission.Id);
                    throw;
                }
            }
        }

        private async Task<RuleOriginalExecutionObservation> RunReadAsync(
            ReadAdmission admission, RuleOriginalExecutionObservationRequest request,
            CancellationToken cancellationToken)
        {
            var acquired = false;
            RuleOriginalExecutionObservation? result = null;
            Exception? error = null;
            try
            {
                if (!await admission.Start.Task.ConfigureAwait(false))
                    ExceptionDispatchInfo.Capture(admission.SetupFailure ??
                        new InvalidOperationException("Retained original read setup was refused.")).Throw();
                await readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfFaulted();
                // Cancellation before physical start is honored. Once started,
                // this exact read and all SQL owners settle without detachment.
                result = await ObserveOriginalRuleExecutionOnConnectionAsync(
                    connection, request, includeCompleteCount: true,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception failure) { error = failure; Record(failure); }
            finally
            {
                if (acquired)
                    try { readGate.Release(); }
                    catch (Exception failure) { error ??= failure; Record(failure); }
            }
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
            return result!;
        }

        private async Task RetireWhenCompletedAsync(ReadAdmission admission,
            Task<RuleOriginalExecutionObservation> actual)
        {
            try { await actual.ConfigureAwait(false); }
            catch (Exception error) { Record(error); }
            finally
            {
                lock (gate)
                {
                    if (reads.TryGetValue(admission.Id, out var active) && ReferenceEquals(active, admission))
                        reads.Remove(admission.Id);
                }
            }
        }

        private async Task JoinReadAsync(ReadAdmission admission)
        {
            if (admission.Actual is { } actual)
                try { await actual.ConfigureAwait(false); } catch (Exception error) { Record(error); }
            if (admission.Retirement is { } retirement)
                try { await retirement.ConfigureAwait(false); } catch (Exception error) { Record(error); }
            lock (gate)
            {
                if (reads.TryGetValue(admission.Id, out var active) && ReferenceEquals(active, admission))
                    reads.Remove(admission.Id);
            }
        }

        internal async Task<IDisposable> EnterWriterPhaseAsync(CancellationToken cancellationToken)
        {
            long id;
            lock (gate)
            {
                if (closing || writerPhase != 0)
                    throw new InvalidOperationException("Original journal writer phase is held.");
                ThrowIfFaulted();
                id = checked(++nextWriter);
                writerPhase = id; // Refuse new reads before joining admitted ones.
            }
            try
            {
                // No cancellation/timeout can detach a read admitted earlier.
                while (true)
                {
                    ReadAdmission? admission = null;
                    lock (gate) foreach (var pending in reads.Values) { admission = pending; break; }
                    if (admission is null) break;
                    await JoinReadAsync(admission).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (closing || writerPhase != id)
                        throw new InvalidOperationException("Original journal writer ownership changed.");
                    ThrowIfFaulted();
                    return new WriterPhase(this, id);
                }
            }
            catch { ReleaseWriterPhase(id); throw; }
        }

        private sealed class WriterPhase(RetainedRuleOriginalContinuityJournalReader reader, long id) : IDisposable
        {
            private RetainedRuleOriginalContinuityJournalReader? owner = reader;
            public void Dispose() => Interlocked.Exchange(ref owner, null)?.ReleaseWriterPhase(id);
        }
        private void ReleaseWriterPhase(long id)
        { lock (gate) if (writerPhase == id) writerPhase = 0; }

        internal void CloseAdmission() { lock (gate) closing = true; }
        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                closing = true;
                return new(closeTask ??= CloseActualAsync());
            }
        }
        private async Task CloseActualAsync()
        {
            // No snapshot allocation is needed after reads are admitted. The
            // dictionary retains a runner even if its post-creation setup failed.
            while (true)
            {
                ReadAdmission? admission = null;
                lock (gate) foreach (var pending in reads.Values) { admission = pending; break; }
                if (admission is null) break;
                await JoinReadAsync(admission).ConfigureAwait(false);
            }
            try { readGate.Dispose(); } catch (Exception error) { Record(error); }
            ThrowIfFaulted();
            // Connection and lifecycle are borrowed, never disposed here.
        }
    }
}
