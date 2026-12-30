using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// Reads an existing selected-profile key through an actual pre-retained provider
/// operation. This helper grants no profile, credential or creation authority.
/// The caller supplies its genuine physical loan and owns the complete helper Task.
/// </summary>
public static class ProfileSecretRead
{
    // A single mutable provider-to-Data receiver shared by historical sources
    // and bounded archive reads. Reservation itself performs no provider work.
    internal sealed class MutableKeyReceiver : IAsyncDisposable
    {
        private readonly ISecretStore store;
        private readonly string name;
        private readonly PlatformHistoricalKeyInputBudget budget;
        private readonly ProfilePhysicalResourceLoan loan;
        private readonly Action<long, int> reserveData;
        private readonly Action<Exception> observeBody, observeRetirement;
        private readonly int maximumBytes;
        private readonly object gate = new();
        private static readonly AsyncLocal<MutableKeyReceiver?> current = new();
        private PlatformSecretReadOperation? operation;
        private bool retained, providerRetired;
        private byte[]? bytes;
        private Task? producer, close;
        private Exception? firstBody, firstRetirement;
        internal MutableKeyReceiver(ISecretStore store, string name, PlatformHistoricalKeyInputBudget budget,
            ProfilePhysicalResourceLoan loan, Action<long, int> reserveData,
            Action<Exception> observeBody, Action<Exception> observeRetirement, int maximumBytes = int.MaxValue)
        {
            this.store = store; this.name = name; this.budget = budget; this.loan = loan;
            this.reserveData = reserveData; this.observeBody = observeBody;
            this.observeRetirement = observeRetirement; this.maximumBytes = maximumBytes;
        }
        internal bool ProviderRetired => providerRetired;
        internal bool HasProviderOperation => operation is not null;
        internal Exception? FirstRetirementFailure => firstRetirement;
        internal byte[] Bytes => providerRetired && producer is { IsCompletedSuccessfully: true } &&
            close is null && bytes is not null ? bytes : throw new InvalidOperationException("The existing key receiver is held.");
        internal Task ProduceAsync(CancellationToken token)
        {
            TaskCompletionSource start;
            lock (gate)
            {
                if (producer is not null || close is not null) throw new InvalidOperationException("The existing key receiver is already issued.");
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                producer = ProduceCoreAsync(start.Task, token);
            }
            start.TrySetResult(); return producer;
        }
        private async Task ProduceCoreAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false); var previous = current.Value; current.Value = this;
            try
            {
                operation = PlatformSecretReadAccess.ReserveMutable(store, name, budget);
                loan.Retain(operation); retained = true;
                await operation.ProduceMutableAsync(token).ConfigureAwait(false);
                using var output = operation.BorrowCompletedMutableOutput();
                if (output.IsNullOrWhiteSpace()) throw new InvalidOperationException("The existing selected-profile key is unavailable; no replacement was created.");
                var count = output.GetCanonicalUtf8ByteCount();
                if (count > maximumBytes) throw new InvalidOperationException("The existing key exceeds the receiver capacity.");
                reserveData(checked(256L + count), 8);
                bytes = new byte[count]; output.CopyCanonicalUtf8To(bytes);
            }
            catch (Exception failure)
            { firstBody ??= failure; try { observeBody(failure); } catch (Exception) { } }
            finally
            {
                if (operation is { } actual)
                    try
                    {
                        if (retained) await loan.RetireAsync(actual).ConfigureAwait(false);
                        else await actual.DisposeAsync().ConfigureAwait(false);
                        providerRetired = true;
                    }
                    catch (Exception failure)
                    { firstRetirement ??= failure; loan.RecordRetirementFailure(failure);
                      try { observeRetirement(failure); } catch (Exception) { } }
                try { current.Value = previous; }
                catch (Exception failure)
                { firstRetirement ??= failure; try { observeRetirement(failure); } catch (Exception) { } }
            }
            if (firstBody is not null) ExceptionDispatchInfo.Capture(firstBody).Throw();
            if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
            if (!providerRetired || bytes is null) throw new InvalidOperationException("The existing key receiver is held.");
        }
        public ValueTask DisposeAsync()
        {
            if (ReferenceEquals(current.Value, this) && producer is { IsCompleted: false })
                throw new InvalidOperationException("The key producer cannot join itself.");
            TaskCompletionSource start;
            lock (gate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); close = CloseAsync(start.Task);
            }
            start.TrySetResult(); return new(close);
        }
        private async Task CloseAsync(Task start)
        {
            await start.ConfigureAwait(false);
            try
            {
                if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception) { }
                if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
                if (operation is not null && !providerRetired) throw new InvalidOperationException("The actual key provider has not retired.");
                if (bytes is { } actualBytes) CryptographicOperations.ZeroMemory(actualBytes);
                bytes = null; operation = null; producer = null;
            }
            catch (Exception failure)
            { firstRetirement ??= failure; try { observeRetirement(failure); } catch (Exception) { }
              ExceptionDispatchInfo.Capture(firstRetirement).Throw(); }
        }
    }

    public static Task<string?> ReadAsync(ISecretStore actualStore, string name,
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken) =>
        ReadAsync(actualStore, name, actualLoan, cancellationToken, recordBodyFailure: null);

    // The exact Data caller may observe its raw operation error before cleanup.
    // This diagnostic callback supplies no physical confirmation or authority.
    internal static async Task<string?> ReadAsync(ISecretStore actualStore, string name,
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken,
        Action<Exception>? recordBodyFailure)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(actualLoan);
        cancellationToken.ThrowIfCancellationRequested();
        PlatformSecretReadOperation? operation = null;
        var retained = false;
        string? value = null;
        Exception? first = null;
        try
        {
            // Reservation is memory-only, and the actual provider also keeps
            // strong custody. No SDK/helper factory runs before the real loan.
            operation = PlatformSecretReadAccess.Reserve(actualStore, name);
            actualLoan.Retain(operation);
            retained = true;
            value = await operation.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error;
            try { recordBodyFailure?.Invoke(error); }
            catch (Exception) { /* Diagnostic failure cannot replace the already held raw A. */ }
            try { ProfileMutationDomain.RecordCurrentBodyFailure(error); }
            catch (Exception) { /* Diagnostic failure cannot replace the already held raw A. */ }
        }
        finally
        {
            if (operation is not null)
            {
                try
                {
                    if (retained)
                        await actualLoan.RetireAsync(operation).ConfigureAwait(false);
                    else
                        // Failed memory-only loan admission never launched SDK work.
                        // Settle that same reserved owner's empty physical join.
                        await operation.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    // RetireAsync admission itself may fail before a cached
                    // child attempt exists. Keep that actual uncertainty in
                    // the loan as well as the earlier outward body failure.
                    if (retained) actualLoan.RecordRetirementFailure(error);
                    first ??= error;
                }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value;
    }
}
