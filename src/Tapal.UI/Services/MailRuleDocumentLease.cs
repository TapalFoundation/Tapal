using System.Collections.Concurrent;
using Tapal.Data.Store;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

/// <summary>
/// Ownership of an established private-document filename, used by rules and
/// local identities. Reuses the retained adjacent LocalDatabaseLease protocol:
/// mandatory Unix flock / Windows sharing exclusion, no lock
/// deletion, no leaf symlink, no supported hard-link or parent-replacement layout.
/// Older clients/raw file writers do not participate in this protocol.
/// </summary>
internal sealed class MailRuleDocumentLease : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);
    private readonly PathGateCustody pathGate;
    private readonly ProfileOwnedDatabaseLease processLease;
    private readonly IProfileMutationParticipant? selectedParticipant;
    private readonly object disposalGate = new();
    private Task? disposal;

    private MailRuleDocumentLease(PathGateCustody pathGate, ProfileOwnedDatabaseLease processLease,
        IProfileMutationParticipant? selectedParticipant)
    { this.pathGate = pathGate; this.processLease = processLease; this.selectedParticipant = selectedParticipant; }

    internal static async Task<MailRuleDocumentLease> AcquireAsync(string path, CancellationToken ct, object? exactCaller = null)
    {
        var canonicalPath = Path.GetFullPath(path);
        var participant = ProfileDocumentMutationOwnership.RequirePathParticipant(canonicalPath, exactCaller);
        var gate = Gates.GetOrAdd(canonicalPath, static _ => new SemaphoreSlim(1, 1));
        var custody = new PathGateCustody(gate);
        ProfileOwnedDatabaseLease? physical = null;
        try
        {
            // The genuine composite reserves/activates before the old path-gate
            // producer starts. Its returned native owner keeps that same ticket
            // throughout the whole long-lived document admission.
            physical = await ProfileOwnedDatabaseLease.AcquireOptionalAsync(canonicalPath,
                participant, exactCaller ?? gate, ct, beforePhysicalAcquisition: async () =>
                {
                    custody.RetainBeforeAcquisition(ProfileMutationDomain.CurrentPhysicalResources);
                    await custody.AcquireAsync(ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
            return new MailRuleDocumentLease(custody, physical, participant);
        }
        catch (Exception body)
        {
            physical?.RecordBodyFailure(body);
            if (participant is null)
            {
                try { if (physical is not null) await physical.DisposeAsync().ConfigureAwait(false); }
                finally { await custody.DisposeAsync().ConfigureAwait(false); }
                throw;
            }
            // A constructor/producer failure remains the outward A. Each real
            // cleanup B stays on the exact composite or previously retained loan.
            try { if (physical is not null) await physical.DisposeAsync().ConfigureAwait(false); }
            catch (Exception retirement) { physical?.RecordRetirementFailure(retirement); }
            try { await custody.DisposeAsync().ConfigureAwait(false); }
            catch (Exception retirement)
            {
                physical?.RecordRetirementFailure(retirement);
                custody.RecordRetirementFailure(retirement);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body).Throw(); throw;
        }
    }

    internal IProfileMutationExecution EnterProfileExecution() => processLease.EnterExecution();
    internal Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer, CancellationToken token)
        => processLease.RunRetainedAsync(actualProducer, token);
    internal void RecordBodyFailure(Exception error) => processLease.RecordBodyFailure(error);
    internal void RequireNotCurrentExecution() => processLease.RequireNotCurrentExecution();

    public ValueTask DisposeAsync()
    {
        RequireNotCurrentExecution();
        lock (disposalGate) return new ValueTask(disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        if (selectedParticipant is null)
        {
            try { await processLease.DisposeAsync().ConfigureAwait(false); }
            finally { await pathGate.DisposeAsync().ConfigureAwait(false); }
            return;
        }
        // This exact participant was privately validated before acquisition.
        // It selects the owned route; the real composite and loan retain authority.
        Exception? firstRetirementFailure = null;
        try { await processLease.DisposeAsync().ConfigureAwait(false); }
        catch (Exception retirement)
        {
            firstRetirementFailure = retirement;
            processLease.RecordRetirementFailure(retirement);
        }
        try { await pathGate.DisposeAsync().ConfigureAwait(false); }
        catch (Exception retirement)
        {
            firstRetirementFailure ??= retirement;
            processLease.RecordRetirementFailure(retirement);
            pathGate.RecordRetirementFailure(retirement);
        }
        if (firstRetirementFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstRetirementFailure).Throw();
    }

    private sealed class PathGateCustody(SemaphoreSlim actualGate) : IAsyncDisposable
    {
        private bool acquired;
        private readonly object gate = new();
        private Task? close;
        private ProfilePhysicalResourceLoan? actualLoan;
        internal void RetainBeforeAcquisition(ProfilePhysicalResourceLoan? loan)
        {
            if (loan is null) return;
            actualLoan = loan;
            loan.Retain(this); // exact current private producer loan, before gate I/O
        }
        internal void RecordRetirementFailure(Exception error) => actualLoan?.RecordRetirementFailure(error);
        internal async Task AcquireAsync(CancellationToken token)
        {
            await actualGate.WaitAsync(token).ConfigureAwait(false);
            lock (gate) acquired = true;
        }
        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                if (close is not null) return new(close);
                try
                {
                    if (acquired) { actualGate.Release(); acquired = false; }
                    close = Task.CompletedTask;
                }
                catch (Exception error) { close = Task.FromException(error); }
                return new(close);
            }
        }
    }
}
