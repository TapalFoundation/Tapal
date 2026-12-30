using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record PhysicalCustody(ProfilePhysicalResourceLoan Loan, IAsyncDisposable ActualOwner);
    private static readonly object profilePhysicalOwnerGate = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAsyncDisposable, PhysicalCustody>
        profilePhysicalOwners = new();

    private static PhysicalCustody? RetainActualProfileSqlResource(IAsyncDisposable actual)
    {
        lock (profilePhysicalOwnerGate)
        {
            if (profilePhysicalOwners.TryGetValue(actual, out var original)) return original;
            var loan = GetActualProfileSqlPhysicalLoan(actual.GetType());
            if (loan is null) return null;
            loan.Retain(actual);
            var owner = new PhysicalCustody(loan, actual);
            profilePhysicalOwners.Add(actual, owner); return owner;
        }
    }

    private static T AcquireProfileSqlPhysicalResource<T>(Func<T> actualFactory)
        where T : class, IAsyncDisposable, IDisposable
    {
        var loan = GetActualProfileSqlPhysicalLoan(typeof(T));
        if (loan is null) return actualFactory();
        var scope = ProfilePhysicalResourceScope<T>.Create(actualFactory, loan);
        var actual = scope.Value;
        lock (profilePhysicalOwnerGate)
            profilePhysicalOwners.Add(actual, new PhysicalCustody(loan, scope.ActualPhysicalOwner));
        return actual;
    }

    private static async Task<T> AcquireProfileSqlPhysicalResourceAsync<T>(Func<Task<T>> actualFactory)
        where T : class, IAsyncDisposable, IDisposable
    {
        var loan = GetActualProfileSqlPhysicalLoan(typeof(T));
        if (loan is null) return await actualFactory().ConfigureAwait(false);
        var scope = await ProfilePhysicalResourceScope<T>.CreateAsync(actualFactory, loan).ConfigureAwait(false);
        var actual = scope.Value;
        lock (profilePhysicalOwnerGate)
            profilePhysicalOwners.Add(actual, new PhysicalCustody(loan, scope.ActualPhysicalOwner));
        return actual;
    }

    private static T RegisterProfileSqlPhysicalResource<T>(T actual) where T : IAsyncDisposable
    { RetainActualProfileSqlResource(actual); return actual; }

    private static ProfileSqlResourceRetirement<T> RetainProfileSqlResource<T>(T actual) where T : IAsyncDisposable
    {
        try { return new ProfileSqlResourceRetirement<T>(actual, RetainActualProfileSqlResource(actual)); }
        catch (Exception bodyFailure)
        {
            if (actual is ProfileOwnedDatabaseLease lifecycle) lifecycle.RecordBodyFailure(bodyFailure);
            throw;
        }
    }

    private static ProfileSqlSynchronousResourceRetirement<T> RetainProfileSqlResourceSynchronously<T>(T actual)
        where T : IAsyncDisposable, IDisposable =>
        new ProfileSqlSynchronousResourceRetirement<T>(actual, RetainActualProfileSqlResource(actual));

    private static ValueTask RetireProfileSqlResourceAsync(IAsyncDisposable actual)
    {
        var loan = RetainActualProfileSqlResource(actual);
        if (loan is null) return actual.DisposeAsync();
        return new(loan.Loan.RetireAsync(loan.ActualOwner));
    }

    private static void RetireProfileSqlResourceSynchronously<T>(T actual)
        where T : IAsyncDisposable, IDisposable
    {
        var loan = RetainActualProfileSqlResource(actual);
        if (loan is null) { actual.Dispose(); return; }
        loan.Loan.RetireSynchronously(loan.ActualOwner);
    }

    private sealed class ProfileSqlResourceRetirement<T> : IAsyncDisposable where T : IAsyncDisposable
    {
        private readonly T actual;
        private readonly PhysicalCustody? loan;
        private Exception? firstBodyFailure;
        internal ProfileSqlResourceRetirement(T actual, PhysicalCustody? loan)
        { this.actual = actual; this.loan = loan; }
        internal void RecordBodyFailure(Exception error)
        {
            if (loan is not null) firstBodyFailure ??= error;
            if (actual is ProfileOwnedDatabaseLease lifecycle)
                lifecycle.RecordBodyFailureForRetirementScope(error, ref firstBodyFailure);
        }
        internal IProfileMutationExecution EnterLifecycleExecution()
        {
            if (actual is not ProfileOwnedDatabaseLease lifecycle)
                throw new InvalidOperationException("Only the retained actual database lease supplies a lifecycle execution.");
            try { return lifecycle.EnterExecution(); }
            catch (Exception bodyFailure) { RecordBodyFailure(bodyFailure); throw; }
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (loan is null) await actual.DisposeAsync().ConfigureAwait(false);
                else await loan.Loan.RetireAsync(loan.ActualOwner).ConfigureAwait(false);
            }
            catch (Exception) when (firstBodyFailure is not null)
            { /* Preserve this scope's raw body failure; its genuine composite or loan retains cleanup debt. */ }
        }
    }

    private sealed class ProfileSqlSynchronousResourceRetirement<T> : IDisposable
        where T : IAsyncDisposable, IDisposable
    {
        private readonly T actual;
        private readonly PhysicalCustody? loan;
        private Exception? firstBodyFailure;
        internal ProfileSqlSynchronousResourceRetirement(T actual, PhysicalCustody? loan)
        { this.actual = actual; this.loan = loan; }
        internal void RecordBodyFailure(Exception error)
        { if (loan is not null) firstBodyFailure ??= error; }
        public void Dispose()
        {
            if (loan is null) { actual.Dispose(); return; }
            try { loan.Loan.RetireSynchronously(loan.ActualOwner); }
            catch (Exception) when (firstBodyFailure is not null)
            { /* Preserve this scope's raw body failure; the loan retains cleanup debt. */ }
        }
    }
}
