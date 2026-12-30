namespace Tapal.Data.Store;

/// <summary>Retains one actual resource owner before its physical factory starts.</summary>
/// <remarks>Physical custody only; this scope grants no profile or capture authority.</remarks>
public sealed class ProfilePhysicalResourceScope<T> : IAsyncDisposable, IDisposable where T : class, IDisposable
{
    private readonly PhysicalOwner physical = new();
    private readonly ProfilePhysicalResourceLoan? loan;
    private Exception? firstBodyFailure;
    private ProfilePhysicalResourceScope(ProfilePhysicalResourceLoan? loan)
    { this.loan = loan; loan?.Retain(physical); }
    public T Value => physical.Actual ?? throw new InvalidOperationException("The physical factory has not supplied its actual resource.");
    internal IAsyncDisposable ActualPhysicalOwner => physical;

    // Existing document callers reserve this same owner before their factory.
    // Their ordinary cleanup remains uncached; a selected loan retires the
    // canonical owner through its existing cached physical retirement path.
    internal static ProfilePhysicalResourceScope<T> CreateDocumentFactorySlot(
        Action? beforePhysicalRetirement, Action observeRetirementFailure)
    {
        var scope = new ProfilePhysicalResourceScope<T>(null);
        scope.physical.PreserveActual = true;
        scope.physical.BeforePhysicalRetirement = beforePhysicalRetirement;
        scope.physical.ObserveRetirementFailure = observeRetirementFailure;
        return scope;
    }

    internal T? DocumentActual => physical.Actual;
    internal void EstablishDocumentActual(T actual)
    {
        if (physical.Actual is not null)
            throw new InvalidOperationException("The document physical factory slot is already established.");
        physical.Actual = actual;
    }
    internal void DisposeDocumentOrdinary() => physical.CloseActual();
    internal ValueTask DisposeDocumentOrdinaryAsync() => physical.CloseActualAsync();

    public static ProfilePhysicalResourceScope<T> Create(Func<T> actualFactory, ProfilePhysicalResourceLoan? actualLoan)
    {
        ArgumentNullException.ThrowIfNull(actualFactory);
        var scope = new ProfilePhysicalResourceScope<T>(actualLoan);
        try
        {
            scope.physical.Actual = actualFactory(); // plain custody before fallible observers
            ArgumentNullException.ThrowIfNull(scope.physical.Actual);
            if (scope.physical.Actual is IAsyncDisposable asynchronous)
                actualLoan?.BindPhysicalAlias(asynchronous, scope.physical);
            return scope;
        }
        catch (Exception error) { scope.RecordBodyFailure(error); throw; }
    }

    public static async Task<ProfilePhysicalResourceScope<T>> CreateAsync(Func<Task<T>> actualFactory,
        ProfilePhysicalResourceLoan? actualLoan)
    {
        ArgumentNullException.ThrowIfNull(actualFactory);
        var scope = new ProfilePhysicalResourceScope<T>(actualLoan);
        try
        {
            scope.physical.Producer = actualFactory(); // exact producer before awaiting it
            ArgumentNullException.ThrowIfNull(scope.physical.Producer);
            scope.physical.Actual = await scope.physical.Producer.ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(scope.physical.Actual);
            if (scope.physical.Actual is IAsyncDisposable asynchronous)
                actualLoan?.BindPhysicalAlias(asynchronous, scope.physical);
            return scope;
        }
        catch (Exception error) { scope.RecordBodyFailure(error); throw; }
    }

    public void RecordBodyFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (loan is null) return;
        firstBodyFailure ??= error;
        ProfileMutationDomain.RecordCurrentBodyFailure(error);
    }

    public async ValueTask DisposeAsync()
    {
        if (loan is null) { await physical.DisposeAsync().ConfigureAwait(false); return; }
        try { await loan.RetireAsync(physical).ConfigureAwait(false); }
        catch (Exception) when (firstBodyFailure is not null)
        { /* The exact scope's raw body error remains outward; the loan holds cleanup debt. */ }
    }
    public void Dispose()
    {
        if (loan is null) { physical.Dispose(); return; }
        try { loan.RetireSynchronously(physical); }
        catch (Exception) when (firstBodyFailure is not null)
        { /* The exact scope's raw body error remains outward; the loan holds cleanup debt. */ }
    }

    private sealed class PhysicalOwner : IAsyncDisposable, IDisposable
    {
        internal T? Actual;
        internal Task<T>? Producer;
        internal bool PreserveActual;
        internal Action? BeforePhysicalRetirement;
        internal Action? ObserveRetirementFailure;
        private readonly object gate = new();
        private Task? retirement;
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (retirement is not null) return new(retirement);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); retirement = admitted.Task;
            }
            _ = CloseAsync(admitted); return new(admitted.Task);
        }
        private async Task CloseAsync(TaskCompletionSource admitted)
        {
            try
            {
                if (Producer is { } producer)
                    try { Actual ??= await producer.ConfigureAwait(false); }
                    catch (Exception) { /* Actual acquisition failure is already a body fact. */ }
                await CloseActualAsync().ConfigureAwait(false);
                if (!PreserveActual) Actual = null;
                admitted.TrySetResult();
            }
            catch (Exception error) { admitted.TrySetException(error); }
        }
        public void Dispose()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (retirement is not null)
                {
                    if (!retirement.IsCompleted) throw new InvalidOperationException("Physical asynchronous retirement is still running.");
                    retirement.GetAwaiter().GetResult(); return;
                }
                if (Producer is { IsCompleted: false })
                    throw new InvalidOperationException("The physical producer cannot be synchronously joined.");
                if (Actual is null && Producer is { IsCompletedSuccessfully: true } producer)
                    Actual = producer.Result; // completed successful task only
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); retirement = admitted.Task;
            }
            try
            {
                CloseActual();
                if (!PreserveActual) Actual = null;
                admitted.TrySetResult();
            }
            catch (Exception error)
            {
                admitted.TrySetException(error);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }

        internal void CloseActual()
        {
            try
            {
                if (Actual is not null) BeforePhysicalRetirement?.Invoke();
                Actual?.Dispose();
            }
            catch
            {
                ObserveRetirementFailure?.Invoke();
                throw;
            }
        }

        internal async ValueTask CloseActualAsync()
        {
            try
            {
                if (Actual is not null) BeforePhysicalRetirement?.Invoke();
                if (Actual is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync().ConfigureAwait(false);
                else Actual?.Dispose();
            }
            catch
            {
                ObserveRetirementFailure?.Invoke();
                throw;
            }
        }
    }
}
