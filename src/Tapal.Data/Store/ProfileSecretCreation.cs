using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>Prepares the exact provider operation in a genuine loan before candidate generation.</summary>
public static class ProfileSecretCreation
{
    private static readonly ConditionalWeakTable<PlatformSecretCreationOperation, Binding> actualReservations = new();

    public static async Task<PlatformSecretCreationOperation> ReserveAsync(ISecretStore actualStore, string name,
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(actualLoan);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = new Binding(actualLoan);
        PlatformSecretCreationOperation? operation = null;
        var retained = false;
        Exception? first = null;
        try
        {
            operation = PlatformSecretCreationAccess.Reserve(actualStore, name);
            actualLoan.Retain(operation);
            retained = true;
            actualReservations.Add(operation, binding);
            return operation;
        }
        catch (Exception error)
        {
            first = error;
            try { ProfileMutationDomain.RecordCurrentBodyFailure(error); } catch (Exception) { }
        }
        if (operation is not null)
        {
            try
            {
                if (retained) await actualLoan.RetireAsync(operation).ConfigureAwait(false);
                else await operation.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { if (retained) actualLoan.RecordRetirementFailure(error); first ??= error; }
        }
        ExceptionDispatchInfo.Capture(first!).Throw();
        throw new InvalidOperationException("The selected creation reservation did not return.");
    }

    public static Task<string> CreateAsync(PlatformSecretCreationOperation actualOperation, string candidate,
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken) =>
        CreateAsync(actualOperation, candidate, actualLoan, cancellationToken, recordBodyFailure: null);

    internal static async Task<string> CreateAsync(PlatformSecretCreationOperation actualOperation, string candidate,
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken, Action<Exception>? recordBodyFailure)
    {
        ArgumentNullException.ThrowIfNull(actualOperation);
        ArgumentNullException.ThrowIfNull(actualLoan);
        if (!actualReservations.TryGetValue(actualOperation, out var binding) || !ReferenceEquals(binding.Loan, actualLoan))
            throw new InvalidOperationException("The exact creation operation was not prepared in this physical loan.");
        string? value = null;
        Exception? first = null;
        try { value = await actualOperation.CreateAsync(candidate, cancellationToken).ConfigureAwait(false); }
        catch (Exception error)
        {
            first = error;
            try { recordBodyFailure?.Invoke(error); } catch (Exception) { }
            try { ProfileMutationDomain.RecordCurrentBodyFailure(error); } catch (Exception) { }
        }
        finally
        {
            try { await actualLoan.RetireAsync(actualOperation).ConfigureAwait(false); }
            catch (Exception error) { actualLoan.RecordRetirementFailure(error); first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value!;
    }

    private sealed class Binding(ProfilePhysicalResourceLoan loan)
    {
        internal readonly ProfilePhysicalResourceLoan Loan = loan;
    }
}
