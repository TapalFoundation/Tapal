using System.Runtime.ExceptionServices;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IClaimedProviderCompletionLifetime
{
    private Task? completionClose;
    public Task CloseClaimedProviderCompletionsAsync()
    {
        if (OperationReplayCompletionFlight.Current is { } child && ReferenceEquals(child.Store,this)) throw CompletionHeld();
        CompletionFlight[] dataOwners;
        lock (completionGate) dataOwners=completionFlights.Where(item=>item.HistoryRemoval is not null).ToArray();
        // DATA has no replay context. Check its original writer ancestry outside
        // store monitors before starting an encompassing join.
        foreach (var owner in dataOwners)
            if (owner.ProfileIntent is { } writer) ProfileMutationDomain.RequireNotCurrentExecution(writer);
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
        {
            if (completionClose is not null) return completionClose;
            var start=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var owners=completionFlights.ToArray();
            completionClose=RunAsync(); completionClosing=true; start.TrySetResult(true); return completionClose;
            async Task RunAsync()
            {
                await start.Task.ConfigureAwait(false); Exception? first=null;
                foreach (var owner in owners)
                    try { await owner.CloseAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; }
                lock(completionGate)
                {
                    RemoveClosedSubscriptionReadFlightsLocked();
                    // Empty live flights do not settle independently prepaid
                    // evidence/read/account loans. Original notification owner
                    // must actually join their rejection/delivery retirement.
                    if(completionEvidenceCredit!=0)first??=CompletionHeld();
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
        }
    }
}
