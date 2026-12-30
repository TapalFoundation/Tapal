using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Data.Store.Sqlite;

namespace Tapal.Data.Store;

/// <summary>
/// Opaque positive receipt. Only the actual distinct Data creator constructs it;
/// externally constructing a nominal interface/binding cannot impersonate it.
/// DatabaseOptions are configuration data for later selected-profile composition,
/// not authority. Do not open/use that store until this creator's lifecycle closes.
/// </summary>
public sealed class OwnedRuleFreshProfileCreationLease : RuleFreshProfileCreationLease, IRuleFreshProfileEnrollmentPhysicalCustody
{
    private static readonly AsyncLocal<OwnedRuleFreshProfileCreationLease?> currentEnrollment = new();
    private readonly RuleFreshProfileCreator owner;
    private readonly ProfilePhysicalResourceLoan enrollmentPhysical;
    private readonly object gate = new();
    private readonly SemaphoreSlim reads = new(1, 1);
    private FreshProfilePhysicalClaim? claim;
    private ProfileOwnedDatabaseLease? lifecycle;
    private SqliteConnection? connection;
    private SqliteLocalMailStore? store;
    private TaskCompletionSource<bool>? drain;
    private int active;
    private int closing;
    private int enrollmentStarted;
    private int consumed;
    private int poisoned;
    private Exception? firstFailure;
    private Task? close;

    internal OwnedRuleFreshProfileCreationLease(RuleFreshProfileCreator owner,
        FreshProfilePhysicalClaim actualClaim, ProfileOwnedDatabaseLease actualLifecycle,
        SqliteConnection actualConnection, SqliteLocalMailStore actualStore, RuleContinuityProfileBinding binding)
    {
        this.owner = owner; claim = actualClaim; lifecycle = actualLifecycle;
        enrollmentPhysical = new(owner.RootOwnership.RecordRetirementFailure);
        connection = actualConnection; store = actualStore; Binding = binding;
        CreationAttemptId = actualClaim.Attempt; PrivateRulesRoot = actualClaim.RulesRoot;
        DatabaseOptions = actualClaim.Options;
    }
    public TapalStoreOptions DatabaseOptions { get; }
    public override IRuleFreshProfileCreationIssuer Issuer => owner;
    public override RuleContinuityProfileBinding Binding { get; }
    public override string CreationAttemptId { get; }
    public override string PrivateRulesRoot { get; }
    public override bool IsCurrentlyOwned => owner.OwnsReceipt(this);
    internal bool OwnsActualResources => Volatile.Read(ref closing) == 0 && Volatile.Read(ref consumed) == 0 && Volatile.Read(ref poisoned) == 0 &&
        owner.RootOwnership.IsOpen && claim is { IsCurrentlyOwned: true } && lifecycle is not null &&
        connection is { State: System.Data.ConnectionState.Open } && store is not null;

    public override Task<T> RunEnrollmentOnceAsync<T>(Func<Task<T>> actualProducer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentlyOwned || enrollmentStarted != 0) throw RuleFreshProfileCreator.Held();
            var promise = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Admit(); enrollmentStarted = 1;
            // The retained promise encompasses actual native/marker work and
            // cleanup. No cancellation token is forwarded after this admission.
            _ = RunEnrollmentActualAsync(actualProducer, promise);
            return promise.Task;
        }
    }
    private async Task RunEnrollmentActualAsync<T>(Func<Task<T>> producer, TaskCompletionSource<T> promise)
    {
        T? result = default; Exception? failure = null;
        try
        {
            if (!IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
            result = await owner.RootOwnership.RunRetainedAsync(async () =>
            {
                var execution = lifecycle!.EnterExecution();
                var previous = currentEnrollment.Value;
                T? produced = default; Exception? first = null;
                try
                {
                    currentEnrollment.Value = this;
                    produced = await (producer() ?? throw RuleFreshProfileCreator.Held()).ConfigureAwait(false);
                }
                catch (Exception error) { first = error; owner.RootOwnership.RecordBodyFailure(error); }
                finally
                {
                    try { currentEnrollment.Value = previous; }
                    catch (Exception error) { first ??= error; owner.RootOwnership.RecordRetirementFailure(error); }
                    try { execution.Dispose(); }
                    catch (Exception error) { first ??= error; owner.RootOwnership.RecordRetirementFailure(error); }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                return produced!;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; Record(error); }
        finally
        {
            // Any result consumes the positive receipt. Persisted partial state
            // is never permission to invoke a fresh attempt again.
            Interlocked.Exchange(ref consumed, 1); owner.Retire(this);
        }
        try { if (failure is null) promise.TrySetResult(result!); else promise.TrySetException(failure); }
        finally { lock (gate) Complete(); }
    }

    public void RetainEnrollmentPhysicalOwner(IAsyncDisposable actualPhysicalOwner)
    {
        ArgumentNullException.ThrowIfNull(actualPhysicalOwner);
        if (!ReferenceEquals(currentEnrollment.Value, this)) throw RuleFreshProfileCreator.Held();
        owner.RootOwnership.RequireCurrent();
        lock (gate)
        {
            if (closing != 0 || enrollmentStarted != 1 || active == 0 || !IsCurrentlyOwned)
                throw RuleFreshProfileCreator.Held();
            // Both the exact current lifecycle loan and this positive lease own
            // the same cached physical prerequisite before its producer starts.
            var physical = ProfileMutationDomain.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held();
            if (ReferenceEquals(actualPhysicalOwner, this) || ReferenceEquals(actualPhysicalOwner, lifecycle) ||
                ReferenceEquals(actualPhysicalOwner, enrollmentPhysical) || ReferenceEquals(actualPhysicalOwner, physical))
                throw RuleFreshProfileCreator.Held();
            physical.Retain(actualPhysicalOwner);
            enrollmentPhysical.Retain(actualPhysicalOwner);
        }
    }

    public Action CaptureEnrollmentPhysicalRetirementGuard()
    {
        if (!ReferenceEquals(currentEnrollment.Value, this)) throw RuleFreshProfileCreator.Held();
        owner.RootOwnership.RequireCurrent();
        lock (gate)
        {
            if (closing != 0 || enrollmentStarted != 1 || active == 0 || !IsCurrentlyOwned)
                throw RuleFreshProfileCreator.Held();
            var physical = ProfileMutationDomain.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held();
            return () =>
            {
                if (physical.FirstRetirementFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
                owner.RootOwnership.RequireConfirmedHigherRetirement();
            };
        }
    }

    public override Task<RuleFreshProfileJournalObservation> ObserveJournalAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
            var promise = new TaskCompletionSource<RuleFreshProfileJournalObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            Admit(); _ = ReadActualAsync(promise); return promise.Task;
        }
    }
    private async Task ReadActualAsync(TaskCompletionSource<RuleFreshProfileJournalObservation> promise)
    {
        var held = false; RuleFreshProfileJournalObservation? result = null; Exception? failure = null;
        try
        {
            await reads.WaitAsync().ConfigureAwait(false); held = true;
            if (!IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
            // No writer is exposed after initialization, no nested operation
            // lease, and no physical cancellation after this admitted read.
            result = await owner.RootOwnership.RunRetainedAsync(async () =>
            {
                var execution = lifecycle!.EnterExecution();
                RuleFreshProfileJournalObservation? observed = null; Exception? bodyFailure = null;
                try { observed = await store!.ReadClaimedFreshProfileJournalAsync(connection!).ConfigureAwait(false); }
                catch (Exception error) { bodyFailure = error; owner.RootOwnership.RecordBodyFailure(error); }
                finally
                {
                    try { execution.Dispose(); }
                    catch (Exception error) { bodyFailure ??= error; owner.RootOwnership.RecordRetirementFailure(error); }
                }
                if (bodyFailure is not null) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
                return observed!;
            }).ConfigureAwait(false);
            if (result.DatabaseEpoch != Binding.DatabaseEpoch || result.JournalHead != 0 ||
                result.CompleteOriginalCount != 0 || !result.AccountsEmpty || !IsCurrentlyOwned)
            throw RuleFreshProfileCreator.Held();
        }
        catch (Exception error) { failure = error; Record(error); }
        finally
        {
            if (held) try { reads.Release(); } catch (Exception error) { failure ??= error; Record(error); owner.RootOwnership.RecordRetirementFailure(error); }
        }
        try { if (failure is null) promise.TrySetResult(result!); else promise.TrySetException(failure); }
        finally { lock (gate) Complete(); }
    }
    private void Admit()
    {
        if (active == 0) drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        checked { active++; }
    }
    private void Complete() { if (--active == 0) drain!.TrySetResult(true); }
    private void Record(Exception error) { lock (gate) firstFailure ??= error; Interlocked.Exchange(ref poisoned, 1); }

    public override ValueTask DisposeAsync()
    {
        lifecycle?.RequireNotCurrentExecution();
        TaskCompletionSource admitted; Task actualWork;
        lock (gate)
        {
            if (close is not null) return new(close);
            actualWork = active == 0 ? Task.CompletedTask : drain!.Task;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = 1; owner.Retire(this); close = admitted.Task;
        }
        _ = CompleteCloseAsync(actualWork, admitted); return new(admitted.Task);
    }
    private async Task CompleteCloseAsync(Task actualWork, TaskCompletionSource completion)
    {
        try { await CloseActualAsync(actualWork).ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }
    private async Task CloseActualAsync(Task admittedWork)
    {
        Exception? first = null;
        try { await admittedWork.ConfigureAwait(false); } catch (Exception error) { first = error; }
        lock (gate) first ??= firstFailure;
        // Actual reads and enrollment have settled. Native/marker/helper B must
        // retire before this connection or its lower lifecycle can be released.
        try { await enrollmentPhysical.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; owner.RootOwnership.RecordRetirementFailure(error); }
        var closingStore = store;
        if (closingStore is not null)
            try { closingStore.RetireFreshProfileInitializationSecrets(); store = null; }
            catch (Exception error) { first ??= error; owner.RootOwnership.RecordRetirementFailure(error); }
        var closingConnection = connection;
        if (closingConnection is not null) try { owner.RootOwnership.RequireConfirmedHigherRetirement(); await lifecycle!.RetireIndependentResourceAsync(closingConnection).ConfigureAwait(false); connection = null; } catch (Exception error) { first ??= error; owner.RootOwnership.RecordRetirementFailure(error); }
        var closingLifecycle = lifecycle;
        if (closingLifecycle is not null) try { await closingLifecycle.DisposeAsync().ConfigureAwait(false); lifecycle = null; } catch (Exception error) { first ??= error; }
        var closingClaim = claim;
        if (closingClaim is not null) try { await closingClaim.DisposeAsync().ConfigureAwait(false); claim = null; } catch (Exception error) { first ??= error; }
        try { reads.Dispose(); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
