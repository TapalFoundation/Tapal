using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

/// <summary>Privately issued read ownership under an actual exclusive pause.</summary>
/// <remarks>It grants no completeness, fresh-profile, restore, effect or replay permission.</remarks>
public sealed class ProfileMutationReadLease : IAsyncDisposable
{
    internal ProfileMutationDomain Domain { get; }
    internal IProfileMutationParticipant Participant { get; }
    internal object ActualOwner { get; }
    internal ProfilePhysicalResourceLoan PhysicalResources { get; }
    private readonly object gate = new();
    private readonly HashSet<Execution> executions = new(ReferenceEqualityComparer.Instance);
    private Task? close;
    private readonly HashSet<IAsyncDisposable> physicalOwners = new(ReferenceEqualityComparer.Instance);
    private readonly List<Exception> retirementFailures = new(64);
    private Exception? firstFailure;
    public Exception? FirstFailure { get { lock (gate) return firstFailure; } }
    public IReadOnlyList<Exception> RetirementFailures { get { lock (gate) return retirementFailures.ToArray(); } }
    // Number of entries in the genuine existing retained diagnostic history.
    // The original bounded list semantics and physical retirement stay unchanged.
    internal int RetainedRetirementFailureCount { get { lock (gate) return retirementFailures.Count; } }
    internal bool PhysicalRetirementConfirmed { get; private set; }

    public void RecordBodyFailure(Exception error)
    { ArgumentNullException.ThrowIfNull(error); lock (gate) firstFailure ??= error; }
    public void RecordRetirementFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (gate) { firstFailure ??= error; if (retirementFailures.Count < 64) retirementFailures.Add(error); }
    }
    public void RetainPhysicalOwner(IAsyncDisposable actualOwner)
    {
        ArgumentNullException.ThrowIfNull(actualOwner);
        lock (gate)
        {
            if (physicalOwners.Contains(actualOwner)) return;
            if (close is not null && !(ProfileMutationDomain.currentRead.Value is { } active && executions.Contains(active) && active.Live))
                throw new InvalidOperationException("New physical read owner admission is closed.");
            if (physicalOwners.Count >= 64) throw new InvalidOperationException("The physical read owner budget is full.");
            physicalOwners.Add(actualOwner); // loan itself must be retained before it starts I/O
        }
    }
    internal ProfileMutationReadLease(ProfileMutationDomain domain, IProfileMutationParticipant participant, object actualOwner)
    {
        Domain = domain; Participant = participant; ActualOwner = actualOwner;
        PhysicalResources = new(RecordRetirementFailure);
        physicalOwners.Add(PhysicalResources);
    }

    internal bool HasLiveExecution(Execution actual)
    { lock (gate) return actual.Live && executions.Contains(actual); }

    public void RequireCurrentOwnership(IProfileMutationParticipant exactParticipant, object exactOwner)
    {
        Domain.RequireCaptureRead(this, exactParticipant, exactOwner);
        lock (gate) if (close is not null && !(ProfileMutationDomain.currentRead.Value is { } current && executions.Contains(current) && current.Live))
            throw new InvalidOperationException("New capture read execution is closed.");
    }

    // This genuine private read owns one actual descriptor slot before lower
    // acquisition starts. The returned composite has one cached real retirement
    // attempt; callers never supply a nominal physical-close confirmation.
    public async Task<ProfileOwnedDatabaseLease> AcquireExistingOwnedDatabaseLifecycleAsync(
        string databasePath, CancellationToken cancellationToken,
        ProfilePhysicalResourceLoan? innerPhysicalResources = null)
    {
        RequireCurrentOwnership(Participant, ActualOwner);
        lock (gate)
            if (ProfileMutationDomain.currentRead.Value is not { } producer ||
                !ReferenceEquals(producer.Owner, this) || !producer.Live || !executions.Contains(producer))
                throw new InvalidOperationException("Database read acquisition requires this read's actual registered producer.");
        var dependencies = innerPhysicalResources ?? PhysicalResources;
        lock (gate)
            if (!physicalOwners.Contains(dependencies))
                throw new InvalidOperationException("The exact physical read dependency was not retained before acquisition.");
        var physical = new ProfileDatabaseLifecycleResourceSlot(RecordRetirementFailure, dependencies);
        RetainPhysicalOwner(physical);
        var diagnostics = new Tapal.Data.Store.Sqlite.ClaimedProviderDiagnosticFaultScope(
            RecordBodyFailure, physical.RecordRetirementFailure);
        try
        {
            var actual = await LocalDatabaseLease.AcquireForProfileAsync(databasePath, cancellationToken,
                requireExisting: true, diagnostics, physical.RetainActual,
                physical.ConfirmAttemptRetired).ConfigureAwait(false);
            return new ProfileOwnedDatabaseLease(actual, null, physical);
        }
        catch (Exception error)
        {
            RecordBodyFailure(error);
            try { await physical.DisposeAsync().ConfigureAwait(false); }
            catch (Exception retirement) { RecordRetirementFailure(retirement); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw(); throw;
        }
    }

    public IDisposable EnterExecution(IProfileMutationParticipant exactParticipant, object exactOwner)
    {
        Domain.RequireCaptureRead(this, exactParticipant, exactOwner);
        lock (gate)
        {
            if (close is not null) throw new InvalidOperationException("New capture read execution is closed.");
            if (executions.Count >= 64) throw new InvalidOperationException("The capture read execution budget is full.");
            var execution = new Execution(this, ProfileMutationDomain.currentRead.Value);
            executions.Add(execution);
            try { ProfileMutationDomain.currentRead.Value = execution; return execution; }
            catch
            {
                executions.Remove(execution); execution.Live = false;
                execution.Settlement.TrySetResult(); throw;
            }
        }
    }

    public Task<T> RunRetainedAsync<T>(IProfileMutationParticipant exactParticipant, object exactOwner,
        Func<Task<T>> actualProducer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualProducer); cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = (Execution)EnterExecution(exactParticipant, exactOwner);
        try
        {
            ProfileMutationDomain.currentRead.Value = execution.Previous;
            _ = RunAsync(actualProducer, execution, completion); return completion.Task;
        }
        catch (Exception error)
        {
            RecordBodyFailure(error);
            try { execution.Dispose(); }
            catch (Exception retirement) { RecordRetirementFailure(retirement); }
            throw;
        }
    }

    private async Task RunAsync<T>(Func<Task<T>> producer, Execution execution, TaskCompletionSource<T> completion)
    {
        var previous = ProfileMutationDomain.currentRead.Value;
        try
        {
            ProfileMutationDomain.currentRead.Value = execution;
            completion.TrySetResult(await producer().ConfigureAwait(false));
        }
        catch (Exception error) { RecordBodyFailure(error); completion.TrySetException(error); }
        finally
        {
            try { execution.Dispose(); }
            catch (Exception retirement) { RecordRetirementFailure(retirement); }
            try { ProfileMutationDomain.currentRead.Value = previous; }
            catch (Exception retirement) { RecordRetirementFailure(retirement); }
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource admitted; Execution[] actual;
        lock (gate)
        {
            if (ProfileMutationDomain.currentRead.Value is { } current && ReferenceEquals(current.Owner, this) && executions.Contains(current) && current.Live)
                throw new InvalidOperationException("A read producer cannot close its encompassing capture read.");
            if (close is not null) return new ValueTask(close);
            actual = executions.ToArray();
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
        }
        _ = CompleteCloseAsync(actual, admitted); return new ValueTask(admitted.Task);
    }

    private async Task CompleteCloseAsync(Execution[] actual, TaskCompletionSource completion)
    {
        try { await CloseAsync(actual, completion).ConfigureAwait(false); }
        catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(FirstFailure ?? error); }
    }

    private async Task CloseAsync(Execution[] actual, TaskCompletionSource completion)
    {
        foreach (var execution in actual) await execution.Settlement.Task.ConfigureAwait(false);
        IAsyncDisposable[] retained; lock (gate) retained = physicalOwners.ToArray();
        foreach (var physical in retained)
            try { await physical.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { RecordRetirementFailure(error); }
        Exception? retirement; lock (gate) retirement = retirementFailures.FirstOrDefault();
        if (retirement is null)
        {
            lock (gate) { PhysicalRetirementConfirmed = true; physicalOwners.Clear(); }
            Domain.RetireCaptureRead(this); completion.TrySetResult();
        }
        else
        {
            // Keep registry + exact physical loans + enclosing exclusive handles.
            completion.TrySetException(FirstFailure ?? retirement);
        }
    }

    internal sealed class Execution(ProfileMutationReadLease owner, Execution? previous) : IDisposable
    {
        internal Execution? Previous { get; } = previous;
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Live = true;
        internal ProfileMutationReadLease Owner => owner;

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (!Live) return;
                Live = false; owner.executions.Remove(this);
                Settlement.TrySetResult();
                if (ReferenceEquals(ProfileMutationDomain.currentRead.Value, this))
                    ProfileMutationDomain.currentRead.Value = Previous;
            }
        }
    }
}
