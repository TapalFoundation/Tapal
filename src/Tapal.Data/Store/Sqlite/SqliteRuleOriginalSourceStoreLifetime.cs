using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IRuleOriginalSourceStoreLifetime
{
    // Admission uses sourceSnapshotGate -> selectedInitializationFlightGate,
    // the same order as StartSourceSnapshot. No physical call/join is under it.
    private bool sourceStoreClosing;
    private bool selectedInitializationClosing;
    private Task? sourceStoreClose;
    private sealed class SourceStoreCloseAdmission
    {
        internal readonly TaskCompletionSource<bool> Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? SelectedInitialization;
    }

    public Task CloseSourceStoreLifetimeAsync()
    {
        RequireNotCurrentSourceSnapshotProducer();
        lock (sourceSnapshotGate)
        {
            if (sourceStoreClose is not null) return sourceStoreClose;
            var admission = new SourceStoreCloseAdmission();
            // Cache the actual task before sealing admission or releasing its
            // start promise. Its body cannot acquire owners or invoke callbacks
            // until both admission gates and the captured initializer are fixed.
            sourceStoreClose = RunSourceStoreCloseAsync(admission);
            sourceStoreClosing = true;
            sourceSnapshotClosing = true;
            lock (selectedInitializationFlightGate)
            {
                selectedInitializationClosing = true;
                admission.SelectedInitialization = selectedInitializationFlight?.Producer;
            }
            admission.Start.TrySetResult(true);
            return sourceStoreClose;
        }
    }

    private async Task RunSourceStoreCloseAsync(SourceStoreCloseAdmission admission)
    {
        await admission.Start.Task.ConfigureAwait(false);
        Exception? first = null; Task? sourceClose = null;
        try { sourceClose = CloseSourceSnapshotReadsAsync(); }
        catch (Exception error) { first = error; }
        // Source Close owns every actual producer/take/result/consumer debt;
        // its admitted readers may themselves be joining this initializer.
        // Both tasks settle without a life lease, gate or encompassing child.
        if (sourceClose is not null)
            try { await sourceClose.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        if (admission.SelectedInitialization is { } initialization)
            try { await initialization.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
